using LagoVista.CloudStorage.DocumentDB;
using LagoVista.CloudStorage.Exceptions;
using LagoVista.CloudStorage.Interfaces;
using LagoVista.CloudStorage.RuntimeControls;
using LagoVista.CloudStorage.Models;
using LagoVista.CloudStorage.Models.Storage;
using LagoVista.CloudStorage.Storage;
using LagoVista.CloudStorage.Storage.ConnectionSettings;
using LagoVista.Core;
using LagoVista.Core.Exceptions;
using LagoVista.Core.Interfaces;
using LagoVista.Core.Models;
using LagoVista.Core.Models.UIMetaData;
using LagoVista.Core.PlatformSupport;
using LagoVista.Core.Validation;
using LagoVista.IoT.Logging.Loggers;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.CloudStorage.Storage.StorageProviders.Mongo
{
    /// <summary>
    /// Mongo-specific document persistence. Common repository concerns such as validation,
    /// caching, dependency processing, audit preparation, and cache invalidation stay above
    /// this boundary so they execute identically regardless of the selected provider.
    /// </summary>
    public sealed partial class MongoDocumentStorageClient : IMongoDocumentStorageClient
    {
        private readonly IMongoDocumentStorageConnectionSettings _settings;
        private readonly IDocumentCollectionNameResolver _collectionNameResolver;
        private readonly IMongoStorageClientFactory _clientFactory;
        private readonly IAdminLogger _logger;
        private readonly IRuntimeControlService _runtimeControls;
        private readonly TrackedReplicationEntities _replicationTracking;
        public string DatabaseName => _settings.DatabaseName;

        public MongoDocumentStorageClient(
            IMongoDocumentStorageConnectionSettings settings,
            IDocumentCollectionNameResolver collectionNameResolver,
            IMongoStorageClientFactory clientFactory,
            IAdminLogger logger = null,
            IRuntimeControlService runtimeControls = null,
            TrackedReplicationEntities replicationTracking = null)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _collectionNameResolver = collectionNameResolver ?? throw new ArgumentNullException(nameof(collectionNameResolver));
            _clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
            _logger = logger;
            _runtimeControls = runtimeControls;
            _replicationTracking = replicationTracking;
            MongoBsonSerialization.Configure();
        }

        private async Task TrackSavedAsync<TEntity>(TEntity item) where TEntity : class, IIDEntity, IOwnedEntity
        {
            var org = item.OwnerOrganization?.Id;
            if (_replicationTracking?.IsSource(org) != true) return;
            try
            {
                var result = await _replicationTracking.RecordSavedAsync(org, TrackedReplicationEntities.EntityBase,
                    typeof(TEntity).Name, item.Id.Value, item.ToBsonDocument(typeof(TEntity)), recordClrType: typeof(TEntity)).ConfigureAwait(false);
                if (result.MissingMedia.Count + result.MissingLibraries.Count > 0)
                    _logger?.AddCustomEvent(LogLevel.Warning, "ReplicationTrackingMissingReference",
                        $"Missing media or library references for {typeof(TEntity).Name} {item.Id.Value}.");
            }
            catch (Exception ex)
            {
                _logger?.AddCustomEvent(LogLevel.Error, "ReplicationTrackingSaveFailed",
                    $"Tracking update failed for {typeof(TEntity).Name} {item.Id.Value}: {ex.GetType().Name}. Run scoped tracking repair.");
            }
        }

        private void LogQuery(string operation, string entityType, string collectionName, string query)
        {
            if (_runtimeControls?.IsEnabled(RuntimeControlCatalog.MongoQueries) != true) return;
            var message = $"Mongo query: Database={_settings.DatabaseName}; Collection={collectionName}; EntityType={entityType}; Query={query}";
            Console.WriteLine($"[MongoDocumentStorageClient__{operation}] {message}");

            _logger?.AddCustomEvent(
                LogLevel.Message,
                $"[MongoDocumentStorageClient__{operation}]",
                message,
                new KeyValuePair<string, string>("provider", "MongoDB"),
                new KeyValuePair<string, string>("database", _settings.DatabaseName),
                new KeyValuePair<string, string>("collection", collectionName),
                new KeyValuePair<string, string>("entityType", entityType),
                new KeyValuePair<string, string>("query", query));
        }

        public async Task<DocumentStorageWriteResult> UpsertRawDocumentAsync(string entityType, string id, string json, string expectedETag = null, CancellationToken cancellationToken = default)
        {
            if (String.IsNullOrWhiteSpace(entityType)) throw new ArgumentException("Entity type is required.", nameof(entityType));
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentException("Document id is required.", nameof(id));
            if (String.IsNullOrWhiteSpace(json)) throw new ArgumentException("Document JSON is required.", nameof(json));

            if (!_collectionNameResolver.TryResolve(_settings.DatabaseName, entityType, out var collectionName))
                throw new InvalidOperationException($"Could not resolve Mongo collection for entity type '{entityType}'.");

            var document = BsonDocument.Parse(json);
            document.Remove("id");
            document["_id"] = id;
            document["EntityType"] = entityType;

            var newETag = CreateETag();
            document["ETag"] = newETag;

            var filter = Builders<BsonDocument>.Filter.And(Builders<BsonDocument>.Filter.Eq("_id", id), Builders<BsonDocument>.Filter.Eq("EntityType", entityType));
            if (!String.IsNullOrWhiteSpace(expectedETag)) filter &= Builders<BsonDocument>.Filter.Eq("ETag", expectedETag);

            var result = await GetBsonCollection(collectionName).ReplaceOneAsync(filter, document, new ReplaceOptions { IsUpsert = String.IsNullOrWhiteSpace(expectedETag) }, cancellationToken).ConfigureAwait(false);
            if (!String.IsNullOrWhiteSpace(expectedETag) && result.MatchedCount == 0)
                throw new ContentModifiedException { EntityType = entityType, Id = id };

            return new DocumentStorageWriteResult { ETag = newETag, StatusCode = result.MatchedCount > 0 ? 200 : 201, RequestCharge = null };
        }

        public async Task DeleteDocumentAsync(string entityType, string id, string partitionKey = null, CancellationToken cancellationToken = default)
        {
            if (String.IsNullOrWhiteSpace(entityType)) throw new ArgumentException("Entity type is required.", nameof(entityType));
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentException("Document id is required.", nameof(id));
            if (!_collectionNameResolver.TryResolve(_settings.DatabaseName, entityType, out var collectionName))
                throw new InvalidOperationException($"Could not resolve Mongo collection for entity type '{entityType}'.");

            var collection = GetBsonCollection(collectionName);
            var filter = Builders<BsonDocument>.Filter.And(Builders<BsonDocument>.Filter.Eq("_id", id), Builders<BsonDocument>.Filter.Eq("EntityType", entityType));
            var result = await collection.DeleteOneAsync(filter, cancellationToken).ConfigureAwait(false);
            if (result.DeletedCount == 0) throw new RecordNotFoundException(entityType, id);
        }

        public async Task<DocumentPage<TProjection>> GetDocumentPageAsync<TProjection>(string entityType = null, string continuationToken = null, int pageSize = 100, CancellationToken cancellationToken = default) where TProjection : class
        {
            if (pageSize <= 0) throw new ArgumentOutOfRangeException(nameof(pageSize));
            var collectionName = String.IsNullOrWhiteSpace(entityType)
                ? _collectionNameResolver.GetFallback(_settings.DatabaseName)
                : _collectionNameResolver.TryResolve(_settings.DatabaseName, entityType, out var resolvedCollectionName)
                    ? resolvedCollectionName
                    : throw new InvalidOperationException($"Could not resolve Mongo collection for entity type '{entityType}'.");

            var collection = GetBsonCollection(collectionName);
            var filters = new List<FilterDefinition<BsonDocument>>();
            if (!String.IsNullOrWhiteSpace(entityType)) filters.Add(Builders<BsonDocument>.Filter.Eq("EntityType", entityType));
            if (!String.IsNullOrWhiteSpace(continuationToken)) filters.Add(Builders<BsonDocument>.Filter.Gt("_id", continuationToken));
            var filter = filters.Count == 0 ? Builders<BsonDocument>.Filter.Empty : Builders<BsonDocument>.Filter.And(filters);
            var documents = await collection.Find(filter).Sort(Builders<BsonDocument>.Sort.Ascending("_id")).Limit(pageSize).ToListAsync(cancellationToken).ConfigureAwait(false);
            var items = documents.Select(ToProjection<TProjection>).ToList();
            return new DocumentPage<TProjection> { Items = items, ContinuationToken = documents.Count == pageSize ? documents.Last()["_id"].AsString : null };
        }

        private static TProjection ToProjection<TProjection>(BsonDocument document) where TProjection : class
        {
            if (typeof(TProjection) == typeof(JObject)) return (TProjection)(object)ToJObject(document);
            EnsureProjectionClassMap<TProjection>();
            return BsonSerializer.Deserialize<TProjection>(document);
        }

        public async Task<OperationResponse<TEntity>> CreateDocumentAsync<TEntity>(TEntity item)
            where TEntity : class, IIDEntity, IKeyedEntity, IOwnedEntity, INamedEntity, INoSQLEntity, IAuditableEntity
        {
            if (item == null) throw new ArgumentNullException(nameof(item));
            var priorETag = item.ETag;
            item.ETag = CreateETag();
            try
            {
                var collection = GetCollection<TEntity>();
                if (AllowsLegacyGuidDocumentId<TEntity>() &&
                    await FindLegacyStoredIdAsync<TEntity>(item.Id.Value).ConfigureAwait(false) != null)
                    throw new ContentModifiedException { EntityType = typeof(TEntity).Name, Id = item.Id };

                await collection.InsertOneAsync(item).ConfigureAwait(false);
                await TrackSavedAsync(item).ConfigureAwait(false);
                return new OperationResponse<TEntity>(item);
            }
            catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                item.ETag = priorETag;
                throw new ContentModifiedException { EntityType = typeof(TEntity).Name, Id = item.Id };
            }
            catch
            {
                item.ETag = priorETag;
                throw;
            }
        }

        public async Task<OperationResponse<TEntity>> UpsertDocumentAsync<TEntity>(TEntity item, string eTag = null)
            where TEntity : class, IIDEntity, IKeyedEntity, IOwnedEntity, INamedEntity, INoSQLEntity, IAuditableEntity
        {
            if (item == null) throw new ArgumentNullException(nameof(item));
            var priorETag = item.ETag;
            var filter = Builders<TEntity>.Filter.And(
                Builders<TEntity>.Filter.Eq("_id", item.Id.Value),
                Builders<TEntity>.Filter.Eq(entity => entity.EntityType, typeof(TEntity).Name));
            if (!String.IsNullOrWhiteSpace(eTag)) filter &= Builders<TEntity>.Filter.Eq(entity => entity.ETag, eTag);
            item.ETag = CreateETag();
            try
            {
                ReplaceOneResult result;
                var collection = GetCollection<TEntity>();
                var options = new ReplaceOptions { IsUpsert = String.IsNullOrWhiteSpace(eTag) };
                if (AllowsLegacyGuidDocumentId<TEntity>())
                {
                    // The CLR identity is canonical N, but an opted-in entity (such as ProductEntity)
                    // can serialize a relational D-format Id. Keep the existing physical Mongo key.
                    var existingId = await FindLegacyStoredIdAsync<TEntity>(item.Id.Value).ConfigureAwait(false);
                    var (replacement, storedFilter) = CreateLegacyReplacement(item, existingId, eTag);
                    result = await GetBsonCollection(collection.CollectionNamespace.CollectionName)
                        .ReplaceOneAsync(storedFilter, replacement, options).ConfigureAwait(false);
                }
                else
                {
                    result = await collection.ReplaceOneAsync(filter, item, options).ConfigureAwait(false);
                }
                if (!String.IsNullOrWhiteSpace(eTag) && result.MatchedCount == 0)
                {
                    item.ETag = priorETag;
                    throw new ContentModifiedException { EntityType = typeof(TEntity).Name, Id = item.Id };
                }
                await TrackSavedAsync(item).ConfigureAwait(false);
                return new OperationResponse<TEntity>(item);
            }
            catch
            {
                if (item.ETag != priorETag && !String.IsNullOrWhiteSpace(eTag)) item.ETag = priorETag;
                throw;
            }
        }

        internal static (BsonDocument Replacement, FilterDefinition<BsonDocument> Filter) CreateLegacyReplacement<TEntity>(
            TEntity item, string existingId, string expectedETag) where TEntity : class
        {
            MongoBsonSerialization.ConfigureForType(typeof(TEntity));
            var replacement = item.ToBsonDocument(typeof(TEntity));
            var storedId = existingId ?? replacement["_id"].AsString;
            replacement["_id"] = storedId;
            if (replacement.Contains(nameof(EntityBase.StoredId)))
                replacement[nameof(EntityBase.StoredId)] = storedId;

            var filter = Builders<BsonDocument>.Filter.Eq("_id", storedId) &
                Builders<BsonDocument>.Filter.Eq("EntityType", typeof(TEntity).Name);
            if (!String.IsNullOrWhiteSpace(expectedETag))
                filter &= Builders<BsonDocument>.Filter.Eq("ETag", expectedETag);

            return (replacement, filter);
        }

        private static bool AllowsLegacyGuidDocumentId<TEntity>() =>
            Attribute.IsDefined(typeof(TEntity), typeof(AllowLegacyGuidDocumentIdAttribute), inherit: true);

        private async Task<string> FindLegacyStoredIdAsync<TEntity>(string id) where TEntity : class
        {
            // Only opted-in entity types may have either physical representation of a GUID.
            if (!Guid.TryParse(id, out var guid)) return null;

            var collection = GetBsonCollection(_collectionNameResolver.Resolve(_settings.DatabaseName, typeof(TEntity), null));
            var filter = Builders<BsonDocument>.Filter.In("_id", new[]
            {
                guid.ToString("D"), guid.ToString("N").ToUpperInvariant()
            }) & Builders<BsonDocument>.Filter.Eq("EntityType", typeof(TEntity).Name);
            var matches = await collection.Find(filter)
                .Project<BsonDocument>(Builders<BsonDocument>.Projection.Include("_id"))
                .Limit(2).ToListAsync().ConfigureAwait(false);

            if (matches.Count > 1)
                throw new InvalidOperationException($"Multiple Mongo documents for {typeof(TEntity).Name} identity '{id}'.");

            return matches.Count == 0 ? null : matches[0]["_id"].AsString;
        }

        private async Task<string> ResolveStoredIdAsync<TEntity>(string id) where TEntity : class
        {
            var normalized = NormalizeStoredId<TEntity>(id);
            return AllowsLegacyGuidDocumentId<TEntity>()
                ? await FindLegacyStoredIdAsync<TEntity>(normalized).ConfigureAwait(false) ?? normalized
                : normalized;
        }

        private static string NormalizeStoredId<TEntity>(string id)
        {
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentException("Document id is required.", nameof(id));

            if (NormalizedId32.IsNormalizedId32(id))
                return id;

            if (AllowsLegacyGuidDocumentId<TEntity>() && GuidString36.IsStrictLowerD(id))
                return id;

            if (Guid.TryParse(id, out var guid))
                return guid.ToString("N").ToUpperInvariant();

            return id;
        }

        public async Task<TEntity> GetDocumentAsync<TEntity>(string id, bool throwOnNotFound = true)
            where TEntity : class, IIDEntity, IKeyedEntity, IOwnedEntity, INamedEntity, INoSQLEntity, IAuditableEntity
        {
            var filter = Builders<TEntity>.Filter.And(
                Builders<TEntity>.Filter.Eq("_id", await ResolveStoredIdAsync<TEntity>(id).ConfigureAwait(false)),
                Builders<TEntity>.Filter.Eq(item => item.EntityType, typeof(TEntity).Name));

            var entity = await GetCollection<TEntity>().Find(filter).FirstOrDefaultAsync().ConfigureAwait(false);
            if (entity == null && throwOnNotFound) throw new RecordNotFoundException(typeof(TEntity).Name, id);
            return entity;
        }

        public Task<TEntity> GetDocumentAsync<TEntity>(string id, string partitionKey, bool throwOnNotFound = true)
            where TEntity : class, IIDEntity, IKeyedEntity, IOwnedEntity, INamedEntity, INoSQLEntity, IAuditableEntity => GetDocumentAsync<TEntity>(id, throwOnNotFound);

        public Task<OperationResponse<TEntity>> DeleteDocumentAsync<TEntity>(string id)
            where TEntity : class, IIDEntity, IKeyedEntity, IOwnedEntity, INamedEntity, INoSQLEntity, IAuditableEntity => DeleteDocumentAsync<TEntity>(id, null);

        public async Task<OperationResponse<TEntity>> DeleteDocumentAsync<TEntity>(string id, string partitionKey)
            where TEntity : class, IIDEntity, IKeyedEntity, IOwnedEntity, INamedEntity, INoSQLEntity, IAuditableEntity
        {
            var filter = Builders<TEntity>.Filter.And(
                Builders<TEntity>.Filter.Eq("_id", await ResolveStoredIdAsync<TEntity>(id).ConfigureAwait(false)),
                Builders<TEntity>.Filter.Eq(item => item.EntityType, typeof(TEntity).Name));

            var document = await GetCollection<TEntity>().FindOneAndDeleteAsync(filter).ConfigureAwait(false);
            if (document == null) throw new RecordNotFoundException(typeof(TEntity).Name, id);
            return new OperationResponse<TEntity>(document);
        }

        public async Task<OperationResponse<TEntity>> PatchDocumentAsync<TEntity>(PatchRequest request)
            where TEntity : class, IIDEntity, IKeyedEntity, IOwnedEntity, INamedEntity, INoSQLEntity, IAuditableEntity
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (String.IsNullOrWhiteSpace(request.Id)) throw new ArgumentException("Patch request id is required.", nameof(request));
            if (request.Steps == null || request.Steps.Count == 0) throw new ArgumentException("Patch request must contain at least one step.", nameof(request));

            var collection = GetCollection<TEntity>();
            var storedId = await ResolveStoredIdAsync<TEntity>(request.Id).ConfigureAwait(false);
            var filter = Builders<TEntity>.Filter.And(
                Builders<TEntity>.Filter.Eq("_id", storedId),
                Builders<TEntity>.Filter.Eq(item => item.EntityType, typeof(TEntity).Name));
            if (!String.IsNullOrWhiteSpace(request.ETag)) filter &= Builders<TEntity>.Filter.Eq(item => item.ETag, request.ETag);

            var updates = request.Steps.Select(CreatePatchUpdate<TEntity>).ToList();
            updates.Add(Builders<TEntity>.Update.Set(item => item.ETag, CreateETag()));
            var entity = await collection.FindOneAndUpdateAsync(filter, Builders<TEntity>.Update.Combine(updates), new FindOneAndUpdateOptions<TEntity> { ReturnDocument = ReturnDocument.After }).ConfigureAwait(false);
            if (entity == null)
            {
                if (!String.IsNullOrWhiteSpace(request.ETag))
                {
                    var existsFilter = Builders<TEntity>.Filter.And(
                        Builders<TEntity>.Filter.Eq("_id", storedId),
                        Builders<TEntity>.Filter.Eq(item => item.EntityType, typeof(TEntity).Name));

                    var exists = await collection.Find(existsFilter).AnyAsync().ConfigureAwait(false);
                    if (exists) throw new ContentModifiedException { EntityType = typeof(TEntity).Name, Id = request.Id };
                }
                throw new RecordNotFoundException(typeof(TEntity).Name, request.Id);
            }
            return new OperationResponse<TEntity>(entity);
        }

        public async Task<InvokeResult> PatchDocumentAsync(Type entityClrType, string entityType, PatchRequest request, CancellationToken cancellationToken = default)
        {
            if (entityClrType == null) throw new ArgumentNullException(nameof(entityClrType));
            if (String.IsNullOrWhiteSpace(entityType)) throw new ArgumentException("Entity type is required.", nameof(entityType));
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (String.IsNullOrWhiteSpace(request.Id)) throw new ArgumentException("Patch request id is required.", nameof(request));
            if (request.Steps == null || request.Steps.Count == 0) throw new ArgumentException("Patch request must contain at least one step.", nameof(request));
            if (!_collectionNameResolver.TryResolve(_settings.DatabaseName, entityType, out var collectionName)) throw new InvalidOperationException($"Could not resolve Mongo collection for entity type '{entityType}'.");

            MongoBsonSerialization.ConfigureForType(entityClrType);

            var collection = GetBsonCollection(collectionName);
            var filter = Builders<BsonDocument>.Filter.And(Builders<BsonDocument>.Filter.Eq("_id", request.Id), Builders<BsonDocument>.Filter.Eq("EntityType", entityType));
            if (!String.IsNullOrWhiteSpace(request.ETag)) filter &= Builders<BsonDocument>.Filter.Eq("ETag", request.ETag);

            var updates = request.Steps.Select(step => CreateRuntimePatchUpdate(entityClrType, step)).ToList();
            updates.Add(Builders<BsonDocument>.Update.Set("ETag", CreateETag()));

            var result = await collection.UpdateOneAsync(filter, Builders<BsonDocument>.Update.Combine(updates), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (result.MatchedCount == 0)
            {
                if (!String.IsNullOrWhiteSpace(request.ETag))
                {
                    var existsFilter = Builders<BsonDocument>.Filter.And(Builders<BsonDocument>.Filter.Eq("_id", request.Id), Builders<BsonDocument>.Filter.Eq("EntityType", entityType));
                    if (await collection.Find(existsFilter).AnyAsync(cancellationToken).ConfigureAwait(false)) throw new ContentModifiedException { EntityType = entityType, Id = request.Id };
                }

                throw new RecordNotFoundException(entityType, request.Id);
            }

            return InvokeResult.Success;
        }

        public async Task<InvokeResult> PatchDocumentAsync(string entityType, PatchRequest request, CancellationToken cancellationToken = default)
        {
            if (String.IsNullOrWhiteSpace(entityType)) throw new ArgumentException("Entity type is required.", nameof(entityType));
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (String.IsNullOrWhiteSpace(request.Id)) throw new ArgumentException("Patch request id is required.", nameof(request));
            if (request.Steps == null || request.Steps.Count == 0) throw new ArgumentException("Patch request must contain at least one step.", nameof(request));
            if (!_collectionNameResolver.TryResolve(_settings.DatabaseName, entityType, out var collectionName)) throw new InvalidOperationException($"Could not resolve Mongo collection for entity type '{entityType}'.");

            var collection = GetBsonCollection(collectionName);
            var filter = Builders<BsonDocument>.Filter.And(Builders<BsonDocument>.Filter.Eq("_id", request.Id), Builders<BsonDocument>.Filter.Eq("EntityType", entityType));
            if (!String.IsNullOrWhiteSpace(request.ETag)) filter &= Builders<BsonDocument>.Filter.Eq("ETag", request.ETag);
            var updates = request.Steps.Select(CreateRuntimePatchUpdate).ToList();
            updates.Add(Builders<BsonDocument>.Update.Set("ETag", CreateETag()));
            var result = await collection.UpdateOneAsync(filter, Builders<BsonDocument>.Update.Combine(updates), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (result.MatchedCount == 0)
            {
                if (!String.IsNullOrWhiteSpace(request.ETag))
                {
                    var existsFilter = Builders<BsonDocument>.Filter.And(Builders<BsonDocument>.Filter.Eq("_id", request.Id), Builders<BsonDocument>.Filter.Eq("EntityType", entityType));
                    if (await collection.Find(existsFilter).AnyAsync(cancellationToken).ConfigureAwait(false)) throw new ContentModifiedException { EntityType = entityType, Id = request.Id };
                }
                throw new RecordNotFoundException(entityType, request.Id);
            }
            return InvokeResult.Success;
        }

        private sealed class PatchValueEnvelope<T>
        {
            public T Value { get; set; }
        }

        private static UpdateDefinition<BsonDocument> CreateRuntimePatchUpdate(Type entityClrType, PatchStep step)
        {
            if (step == null) throw new ArgumentException("Patch request contains a null step.");
            var path = ToMongoPath(step);

            switch (step.Op)
            {
                case PatchOp.Set:
                case PatchOp.Add:
                    return Builders<BsonDocument>.Update.Set(path, ToTypedBsonValue(entityClrType, step));
                case PatchOp.Remove:
                    return Builders<BsonDocument>.Update.Unset(path);
                default:
                    throw new NotSupportedException($"Patch operation '{step.Op}' is not supported by the Mongo document client.");
            }
        }

        private static BsonValue ToTypedBsonValue(Type entityClrType, PatchStep step)
        {
            if (step.Value == null || step.Value.Type == JTokenType.Null) return BsonNull.Value;

            var valueType = ResolvePatchValueType(entityClrType, step.LogicalPath);
            if (valueType == null)
                throw new InvalidOperationException($"Could not resolve CLR property type for patch path '{step.LogicalPath}' on '{entityClrType.FullName}'.");

            MongoBsonSerialization.ConfigureForType(valueType);

            var serializer = JsonSerializer.CreateDefault();
            var clrValue = step.Value.ToObject(valueType, serializer);

            var envelopeType = typeof(PatchValueEnvelope<>).MakeGenericType(valueType);
            var envelope = Activator.CreateInstance(envelopeType);
            envelopeType.GetProperty(nameof(PatchValueEnvelope<int>.Value)).SetValue(envelope, clrValue);

            var document = envelope.ToBsonDocument(envelopeType);
            return document[nameof(PatchValueEnvelope<int>.Value)];
        }

        private static Type ResolvePatchValueType(Type entityClrType, string logicalPath)
        {
            if (entityClrType == null || String.IsNullOrWhiteSpace(logicalPath)) return null;

            var currentType = entityClrType;
            var segments = logicalPath.Trim().TrimStart('/').Replace('/', '.').Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries);

            foreach (var segment in segments)
            {
                var property = currentType.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                    .FirstOrDefault(candidate => String.Equals(candidate.Name, segment, StringComparison.OrdinalIgnoreCase));

                if (property == null) return null;
                currentType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            }

            return currentType;
        }

        private static UpdateDefinition<BsonDocument> CreateRuntimePatchUpdate(PatchStep step)
        {
            if (step == null) throw new ArgumentException("Patch request contains a null step.");
            var path = ToMongoPath(step);
            switch (step.Op)
            {
                case PatchOp.Set:
                case PatchOp.Add: return Builders<BsonDocument>.Update.Set(path, ToBsonValue(step.Value));
                case PatchOp.Remove: return Builders<BsonDocument>.Update.Unset(path);
                default: throw new NotSupportedException($"Patch operation '{step.Op}' is not supported by the Mongo document client.");
            }
        }

        public async Task<IEnumerable<TEntity>> QueryAsync<TEntity>(Expression<Func<TEntity, bool>> query)
            where TEntity : class, IIDEntity, IKeyedEntity, IOwnedEntity, INamedEntity, INoSQLEntity, IAuditableEntity
        {
            if (query == null) throw new ArgumentNullException(nameof(query));

            var collection = GetCollection<TEntity>();
            var filter = Builders<TEntity>.Filter.And(
                Builders<TEntity>.Filter.Where(query),
                Builders<TEntity>.Filter.Eq(item => item.EntityType, typeof(TEntity).Name));

            LogQuery(nameof(QueryAsync), typeof(TEntity).Name, collection.CollectionNamespace.CollectionName, query.ToString());

            return await collection.Find(filter).ToListAsync().ConfigureAwait(false);
        }

        public async Task<ListResponse<TEntity>> QueryAsync<TEntity>(Expression<Func<TEntity, bool>> query, ListRequest listRequest)
            where TEntity : class, IIDEntity, IKeyedEntity, IOwnedEntity, INamedEntity, INoSQLEntity, IAuditableEntity
        {
            if (query == null) throw new ArgumentNullException(nameof(query));
            if (listRequest == null) throw new ArgumentNullException(nameof(listRequest));

            var collection = GetCollection<TEntity>();
            LogQuery(nameof(QueryAsync), typeof(TEntity).Name, collection.CollectionNamespace.CollectionName,
                $"{query}; PageIndex={listRequest.PageIndex}; PageSize={listRequest.PageSize}; ShowDeleted={listRequest.ShowDeleted}; ShowDrafts={listRequest.ShowDrafts}");
            var find = collection.Find(CreatePagedQueryFilter(query, listRequest));
            var sortProperty = ListRequestSortResolver.ResolveProperty<TEntity>(listRequest);
            if (sortProperty != null)
            {
                var descending = ListRequestSortResolver.IsDescending(listRequest);
                var primary = descending
                    ? Builders<TEntity>.Sort.Descending(sortProperty.Name)
                    : Builders<TEntity>.Sort.Ascending(sortProperty.Name);
                var tieBreaker = descending
                    ? Builders<TEntity>.Sort.Descending("_id")
                    : Builders<TEntity>.Sort.Ascending("_id");
                find = find.Sort(Builders<TEntity>.Sort.Combine(primary, tieBreaker));
            }

            return await CreateListResponseAsync(find, listRequest).ConfigureAwait(false);
        }

        public Task<ListResponse<TEntity>> QueryAsync<TEntity>(Expression<Func<TEntity, bool>> query, Expression<Func<TEntity, string>> sort, ListRequest listRequest)
            where TEntity : class, IIDEntity, IKeyedEntity, IOwnedEntity, INamedEntity, INoSQLEntity, IAuditableEntity => QueryAsync(query, sort, listRequest, false);

        public async Task<ListResponse<TEntity>> QueryAsync<TEntity>(Expression<Func<TEntity, bool>> query, Expression<Func<TEntity, string>> sort, ListRequest listRequest, bool descending)
            where TEntity : class, IIDEntity, IKeyedEntity, IOwnedEntity, INamedEntity, INoSQLEntity, IAuditableEntity
        {
            if (query == null) throw new ArgumentNullException(nameof(query));
            if (sort == null) throw new ArgumentNullException(nameof(sort));
            if (listRequest == null) throw new ArgumentNullException(nameof(listRequest));
            var find = GetCollection<TEntity>().Find(CreatePagedQueryFilter(query, listRequest));
            var objectSort = Expression.Lambda<Func<TEntity, object>>(Expression.Convert(sort.Body, typeof(object)), sort.Parameters[0]);
            var sortDefinition = descending ? Builders<TEntity>.Sort.Descending(objectSort) : Builders<TEntity>.Sort.Ascending(objectSort);
            var items = await find.Sort(sortDefinition).Skip(Math.Max(0, listRequest.PageIndex - 1) * listRequest.PageSize).Limit(listRequest.PageSize).ToListAsync().ConfigureAwait(false);
            return ListResponse<TEntity>.Create(listRequest, items);
        }

        public Task<ListResponse<TEntity>> QueryAsync<TEntity, TKey>(Expression<Func<TEntity, bool>> query, Expression<Func<TEntity, TKey>> sort, ListRequest listRequest, bool descending)
            where TEntity : class, IIDEntity, IKeyedEntity, IOwnedEntity, INamedEntity, INoSQLEntity, IAuditableEntity
        {
            if (query == null) throw new ArgumentNullException(nameof(query));
            if (sort == null) throw new ArgumentNullException(nameof(sort));
            if (listRequest == null) throw new ArgumentNullException(nameof(listRequest));
            var find = GetCollection<TEntity>().Find(CreatePagedQueryFilter(query, listRequest));
            var sortDefinition = descending ? Builders<TEntity>.Sort.Descending(sort) : Builders<TEntity>.Sort.Ascending(sort);
            return CreateListResponseAsync(find.Sort(sortDefinition), listRequest);
        }

        public async Task<ListResponse<TEntity>> QueryAllAsync<TEntity>(Expression<Func<TEntity, bool>> query, ListRequest listRequest)
            where TEntity : class, IIDEntity, IKeyedEntity, IOwnedEntity, INamedEntity, INoSQLEntity, IAuditableEntity
        {
            if (query == null) throw new ArgumentNullException(nameof(query));
            if (listRequest == null) throw new ArgumentNullException(nameof(listRequest));

            var items = await GetCollection<TEntity>()
                .Find(Builders<TEntity>.Filter.Where(query))
                .Skip(Math.Max(0, listRequest.PageIndex - 1) * listRequest.PageSize)
                .Limit(listRequest.PageSize)
                .ToListAsync()
                .ConfigureAwait(false);

            return ListResponse<TEntity>.Create(listRequest, items);
        }

        public async Task<ListResponse<TEntity>> QueryAllAsync<TEntity, TKey>(Expression<Func<TEntity, bool>> query, Expression<Func<TEntity, TKey>> sort, ListRequest listRequest, bool descending)
            where TEntity : class, IIDEntity, IKeyedEntity, IOwnedEntity, INamedEntity, INoSQLEntity, IAuditableEntity
        {
            if (query == null) throw new ArgumentNullException(nameof(query));
            if (sort == null) throw new ArgumentNullException(nameof(sort));
            if (listRequest == null) throw new ArgumentNullException(nameof(listRequest));

            var find = GetCollection<TEntity>().Find(Builders<TEntity>.Filter.Where(query));
            var sortDefinition = descending ? Builders<TEntity>.Sort.Descending(sort) : Builders<TEntity>.Sort.Ascending(sort);

            return await CreateListResponseAsync(find.Sort(sortDefinition), listRequest).ConfigureAwait(false);
        }
        public async Task<ListResponse<TEntityFactory>> QuerySummaryAsync<TEntityFactory>(string entityType, Expression<Func<TEntityFactory, bool>> query, Expression<Func<TEntityFactory, string>> sort, ListRequest listRequest, bool descending)
            where TEntityFactory : class, ISummaryFactory, INoSQLEntity, ICategorized, IAuditableEntity
        {
            if (String.IsNullOrWhiteSpace(entityType))
                throw new ArgumentException("Entity type is required.", nameof(entityType));

            if (query == null)
                throw new ArgumentNullException(nameof(query));

            if (listRequest == null)
                throw new ArgumentNullException(nameof(listRequest));

            var collection = GetCollection<TEntityFactory>();

            var filters = new List<FilterDefinition<TEntityFactory>>
            {
                Builders<TEntityFactory>.Filter.Where(NormalizeGuidString36Comparisons(query)),
                Builders<TEntityFactory>.Filter.Eq(item => item.EntityType, entityType)
            };

            if (!listRequest.ShowDeleted)
            {
                filters.Add(Builders<TEntityFactory>.Filter.Or(
                    Builders<TEntityFactory>.Filter.Exists("IsDeleted", false),
                    Builders<TEntityFactory>.Filter.Eq("IsDeleted", false)));
            }

            if (!listRequest.ShowDrafts)
            {
                filters.Add(Builders<TEntityFactory>.Filter.Or(
                    Builders<TEntityFactory>.Filter.Exists("IsDraft", false),
                    Builders<TEntityFactory>.Filter.Eq("IsDraft", false)));
            }

            if (!String.IsNullOrWhiteSpace(listRequest.CategoryKey))
                filters.Add(Builders<TEntityFactory>.Filter.Eq(item => item.Category.Key, listRequest.CategoryKey));

            var searchFilter = CreateSummarySearchFilter<TEntityFactory>(listRequest.SearchText);
            if (searchFilter != null)
                filters.Add(searchFilter);

            var filter = Builders<TEntityFactory>.Filter.And(filters);
            LogQuery(nameof(QuerySummaryAsync), entityType, collection.CollectionNamespace.CollectionName,
                $"{query}; PageIndex={listRequest.PageIndex}; PageSize={listRequest.PageSize}; ShowDeleted={listRequest.ShowDeleted}; ShowDrafts={listRequest.ShowDrafts}; CategoryKey={listRequest.CategoryKey}");
            var find = collection.Find(filter);

            var summarySort = ResolveSummarySortDefinition(sort, listRequest, descending);
            if (summarySort != null)
                find = find.Sort(summarySort);

            var entities = await find
                .Skip(Math.Max(0, listRequest.PageIndex - 1) * listRequest.PageSize)
                .Limit(listRequest.PageSize)
                .ToListAsync()
                .ConfigureAwait(false);

            return ListResponse<TEntityFactory>.Create(listRequest, entities);
        }

        internal static FilterDefinition<TEntityFactory> CreateSummarySearchFilter<TEntityFactory>(string searchText)
        {
            return String.IsNullOrWhiteSpace(searchText) ? null :
                Builders<TEntityFactory>.Filter.Regex("Name", new BsonRegularExpression(Regex.Escape(searchText), "i"));
        }

        internal static SortDefinition<TEntityFactory> ResolveSummarySortDefinition<TEntityFactory>(
            Expression<Func<TEntityFactory, string>> sort, ListRequest listRequest, bool descending)
        {
            // The repository has already resolved explicit OrderBy/OrderByDesc.
            // Standard sort headers only override the repository default when no explicit order is set.
            if (listRequest.OrderBy == null && listRequest.OrderByDesc == null)
            {
                var field = listRequest.SortField?.Trim().ToLowerInvariant() switch
                {
                    "name" => "Name",
                    "rating" => "Stars",
                    "creationdate" => "CreationDate",
                    "lastupdatedate" => "LastUpdatedDate",
                    "lastupdateddate" => "LastUpdatedDate",
                    _ => null
                };
                if (field != null)
                    return listRequest.SortDescending == true
                        ? Builders<TEntityFactory>.Sort.Descending(field)
                        : Builders<TEntityFactory>.Sort.Ascending(field);

                if (String.IsNullOrWhiteSpace(listRequest.SortField) && listRequest.SortDescending.HasValue)
                    descending = listRequest.SortDescending.Value;
            }

            return sort == null ? null : CreateSummarySortDefinition(sort, descending);
        }

        // UtcTimestamp is persisted as a scalar BSON string. When a repository passes
        // item => item.LastUpdatedDate to a string-typed sort API, C# inserts an implicit
        // UtcTimestamp-to-string conversion that MongoDB LINQ cannot translate.
        // Sort by the original typed member instead, so the driver resolves its actual
        // serialized field name without converting or targeting a nonexistent .Value.
        internal static SortDefinition<TEntityFactory> CreateSummarySortDefinition<TEntityFactory>(
            Expression<Func<TEntityFactory, string>> sort, bool descending)
        {
            if (sort == null) throw new ArgumentNullException(nameof(sort));

            if (sort.Body is UnaryExpression conversion &&
                conversion.NodeType == ExpressionType.Convert &&
                conversion.Type == typeof(string) &&
                conversion.Operand is MemberExpression member &&
                member.Type == typeof(UtcTimestamp))
            {
                var timestampSort = Expression.Lambda<Func<TEntityFactory, UtcTimestamp>>(member, sort.Parameters);
                return descending
                    ? Builders<TEntityFactory>.Sort.Descending(timestampSort)
                    : Builders<TEntityFactory>.Sort.Ascending(timestampSort);
            }

            // EntityBase.Id is a NormalizedId32 serialized as MongoDB's _id.
            // Preserve the mapped member instead of translating its implicit string conversion.
            if (sort.Body is UnaryExpression idConversion &&
                idConversion.NodeType == ExpressionType.Convert &&
                idConversion.Type == typeof(string) &&
                idConversion.Operand is MemberExpression idMember &&
                idMember.Type == typeof(NormalizedId32))
            {
                var idSort = Expression.Lambda<Func<TEntityFactory, NormalizedId32>>(idMember, sort.Parameters);
                return descending
                    ? Builders<TEntityFactory>.Sort.Descending(idSort)
                    : Builders<TEntityFactory>.Sort.Ascending(idSort);
            }

            return descending
                ? Builders<TEntityFactory>.Sort.Descending(sort)
                : Builders<TEntityFactory>.Sort.Ascending(sort);
        }

        private static async Task<ListResponse<TEntity>> CreateListResponseAsync<TEntity>(IFindFluent<TEntity, TEntity> find, ListRequest listRequest) where TEntity : class
        {
            var items = await find.Skip(Math.Max(0, listRequest.PageIndex - 1) * listRequest.PageSize).Limit(listRequest.PageSize).ToListAsync().ConfigureAwait(false);
            return ListResponse<TEntity>.Create(listRequest, items);
        }

        private static FilterDefinition<TEntity> CreatePagedQueryFilter<TEntity>(Expression<Func<TEntity, bool>> query, ListRequest listRequest)
            where TEntity : class, IIDEntity, IKeyedEntity, IOwnedEntity, INamedEntity, INoSQLEntity, IAuditableEntity
        {
            var filters = new List<FilterDefinition<TEntity>> { Builders<TEntity>.Filter.Where(query), Builders<TEntity>.Filter.Eq(item => item.EntityType, typeof(TEntity).Name) };
            if (!listRequest.ShowDeleted) filters.Add(Builders<TEntity>.Filter.Or(Builders<TEntity>.Filter.Exists("IsDeleted", false), Builders<TEntity>.Filter.Eq("IsDeleted", false)));
            if (!listRequest.ShowDrafts) filters.Add(Builders<TEntity>.Filter.Or(Builders<TEntity>.Filter.Exists("IsDraft", false), Builders<TEntity>.Filter.Eq("IsDraft", false)));
            return Builders<TEntity>.Filter.And(filters);
        }

        public async Task<IEnumerable<TResult>> QueryKnownAsync<TResult>(string entityType, DocumentQueryRequest request, CancellationToken cancellationToken = default) where TResult : class
        {
            if (String.IsNullOrWhiteSpace(entityType)) throw new ArgumentException("Entity type is required for Mongo known-query routing.", nameof(entityType));
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (!_collectionNameResolver.TryResolve(_settings.DatabaseName, entityType, out var collectionName)) throw new InvalidOperationException($"Could not resolve Mongo collection for entity type '{entityType}'.");
            var collection = GetBsonCollection(collectionName);
            switch (request.QueryType)
            {
                case DocumentQueryType.EntityUtilsReadyChecklistCandidates: return await QueryChecklistCandidatesAsync<TResult>(collection, BuildReadyChecklistFilter(request), request.GetRequired<int>("maxItems"), cancellationToken).ConfigureAwait(false);
                case DocumentQueryType.EntityUtilsReadyChecklistCount:
                    return new[] { (TResult)(object)new DocumentCountResult { Count = checked((int)await collection.CountDocumentsAsync(BuildReadyChecklistFilter(request), cancellationToken: cancellationToken).ConfigureAwait(false)) } };
                case DocumentQueryType.EntityUtilsBlockedChecklistCandidates: return await QueryChecklistCandidatesAsync<TResult>(collection, BuildBlockedChecklistFilter(request), request.GetRequired<int>("maxItems"), cancellationToken).ConfigureAwait(false);
                case DocumentQueryType.EntityUtilsCompletedChecklistCandidates: return await QueryCompletedChecklistCandidatesAsync<TResult>(collection, request, cancellationToken).ConfigureAwait(false);
                case DocumentQueryType.EntityUtilsCompletedChecklistCount: return new[] { (TResult)(object)new DocumentCountResult { Count = checked((int)await CountCompletedChecklistCandidatesAsync(collection, request, cancellationToken).ConfigureAwait(false)) } };
                case DocumentQueryType.EntityUtilsDocumentsByFieldValue: return await QueryEntityUtilsByFieldValueAsync<TResult>(collection, request, cancellationToken).ConfigureAwait(false);
                case DocumentQueryType.EntityUtilsDocumentsByStatusIds: return await QueryEntityUtilsByStatusIdsAsync<TResult>(collection, request, cancellationToken).ConfigureAwait(false);
                case DocumentQueryType.EntityUtilsDocumentsWithEmptyField: return await QueryEntityUtilsWithEmptyFieldAsync<TResult>(collection, request, cancellationToken).ConfigureAwait(false);
                case DocumentQueryType.CustomerIndustryNicheSalesStageCounts:
                    return Deserialize<TResult>(await collection.Aggregate<BsonDocument>(new BsonDocument[] { new BsonDocument("$match", new BsonDocument { { "EntityType", "CustomerEntity" }, { "OwnerOrganization.Id", request.GetRequired<string>("orgId") } }), new BsonDocument("$group", new BsonDocument { { "_id", new BsonDocument { { "Industry", "$Industry" }, { "IndustryNiche", "$IndustryNiche" }, { "SalesStage", "$SalesStage" } } }, { "CountLeads", new BsonDocument("$sum", 1) } }), new BsonDocument("$project", new BsonDocument { { "_id", 0 }, { "Industry", "$_id.Industry" }, { "IndustryNiche", "$_id.IndustryNiche" }, { "SalesStage", "$_id.SalesStage" }, { "CountLeads", 1 } }) }).ToListAsync(cancellationToken).ConfigureAwait(false));
                case DocumentQueryType.EntityUtilsDocumentsByType:
                case DocumentQueryType.EntityUtilsDocumentById: return await QueryEntityUtilsDocumentsAsync<TResult>(collection, request, cancellationToken).ConfigureAwait(false);
                case DocumentQueryType.EntityUtilsCountByType:
                    return new[] { (TResult)(object)new DocumentCountResult { Count = checked((int)await collection.CountDocumentsAsync(new BsonDocument { { "EntityType", request.GetRequired<string>("entityType") }, { "OwnerOrganization.Id", request.GetRequired<string>("orgId") } }, cancellationToken: cancellationToken).ConfigureAwait(false)) } };
                case DocumentQueryType.EntityPreparationCandidateById:
                case DocumentQueryType.EntityPreparationCandidatesByType:
                case DocumentQueryType.IncompleteEntityPreparationCandidatesByType: return await QueryPreparationAsync<TResult>(collection, request, cancellationToken).ConfigureAwait(false);
                case DocumentQueryType.EntityListItems:
                case DocumentQueryType.EntityListHeaders:
                case DocumentQueryType.EntityListCategories: return await QueryEntityListAsync<TResult>(collection, request, cancellationToken).ConfigureAwait(false);
                default: throw new NotSupportedException($"Registered document query '{request.QueryType}' is not implemented by the Mongo provider.");
            }
        }

        private static async Task<IEnumerable<TResult>> QueryChecklistCandidatesAsync<TResult>(IMongoCollection<BsonDocument> collection, FilterDefinition<BsonDocument> filter, int maxItems, CancellationToken cancellationToken) where TResult : class
        {
            var documents = await collection.Find(filter).Sort(Builders<BsonDocument>.Sort.Ascending("Name")).Limit(Math.Min(maxItems, 5000)).Project(new BsonDocument { { "_id", 1 }, { "EntityType", 1 }, { "Name", 1 }, { "Key", 1 }, { "Description", 1 }, { "ChecklistStatus", 1 } }).ToListAsync(cancellationToken).ConfigureAwait(false);
            return Deserialize<TResult>(documents);
        }

        private static FilterDefinition<BsonDocument> BuildChecklistStepCompletedFilter(string stepKey) => Builders<BsonDocument>.Filter.ElemMatch<BsonValue>("ChecklistStatus", new BsonDocument { { "StepKey", stepKey }, { "LastRun", new BsonDocument { { "$exists", true }, { "$ne", BsonNull.Value } } } });

        private static FilterDefinition<BsonDocument> BuildReadyChecklistFilter(DocumentQueryRequest request)
        {
            var filters = new List<FilterDefinition<BsonDocument>> { Builders<BsonDocument>.Filter.Eq("EntityType", request.GetRequired<string>("entityType")), Builders<BsonDocument>.Filter.Eq("OwnerOrganization.Id", request.GetRequired<string>("orgId")) };
            foreach (var stepKey in request.GetRequired<List<string>>("requiredStepKeys")) filters.Add(BuildChecklistStepCompletedFilter(stepKey));
            filters.Add(Builders<BsonDocument>.Filter.Or(request.GetRequired<List<string>>("targetStepKeys").Select(stepKey => Builders<BsonDocument>.Filter.Not(BuildChecklistStepCompletedFilter(stepKey))).ToList()));
            return Builders<BsonDocument>.Filter.And(filters);
        }

        private static FilterDefinition<BsonDocument> BuildBlockedChecklistFilter(DocumentQueryRequest request)
        {
            var incompletePrerequisites = request.GetRequired<List<string>>("requiredStepKeys").Select(stepKey => Builders<BsonDocument>.Filter.Not(BuildChecklistStepCompletedFilter(stepKey))).ToList();
            return Builders<BsonDocument>.Filter.And(Builders<BsonDocument>.Filter.Eq("EntityType", request.GetRequired<string>("entityType")), Builders<BsonDocument>.Filter.Eq("OwnerOrganization.Id", request.GetRequired<string>("orgId")), Builders<BsonDocument>.Filter.Or(incompletePrerequisites));
        }

        private static Task<long> CountCompletedChecklistCandidatesAsync(IMongoCollection<BsonDocument> collection, DocumentQueryRequest request, CancellationToken cancellationToken) => collection.CountDocumentsAsync(BuildCompletedChecklistFilter(request), cancellationToken: cancellationToken);

        private static async Task<IEnumerable<TResult>> QueryCompletedChecklistCandidatesAsync<TResult>(IMongoCollection<BsonDocument> collection, DocumentQueryRequest request, CancellationToken cancellationToken) where TResult : class
        {
            var documents = await collection.Find(BuildCompletedChecklistFilter(request)).Sort(Builders<BsonDocument>.Sort.Ascending("Name")).Limit(Math.Min(request.GetRequired<int>("maxItems"), 5000)).Project(new BsonDocument { { "_id", 1 }, { "EntityType", 1 }, { "Name", 1 }, { "Key", 1 }, { "Description", 1 }, { "ChecklistStatus", 1 } }).ToListAsync(cancellationToken).ConfigureAwait(false);
            return Deserialize<TResult>(documents);
        }

        private static FilterDefinition<BsonDocument> BuildCompletedChecklistFilter(DocumentQueryRequest request)
        {
            var filters = new List<FilterDefinition<BsonDocument>> { Builders<BsonDocument>.Filter.Eq("EntityType", request.GetRequired<string>("entityType")), Builders<BsonDocument>.Filter.Eq("OwnerOrganization.Id", request.GetRequired<string>("orgId")) };
            foreach (var stepKey in request.GetRequired<List<string>>("stepKeys")) filters.Add(Builders<BsonDocument>.Filter.ElemMatch<BsonValue>("ChecklistStatus", new BsonDocument { { "StepKey", stepKey }, { "LastRun", new BsonDocument { { "$exists", true }, { "$ne", BsonNull.Value } } } }));
            return Builders<BsonDocument>.Filter.And(filters);
        }

        private static async Task<IEnumerable<TResult>> QueryEntityUtilsByFieldValueAsync<TResult>(IMongoCollection<BsonDocument> collection, DocumentQueryRequest request, CancellationToken cancellationToken) where TResult : class
        {
            var filter = Builders<BsonDocument>.Filter.And(Builders<BsonDocument>.Filter.Eq("EntityType", request.GetRequired<string>("entityType")), Builders<BsonDocument>.Filter.Eq("OwnerOrganization.Id", request.GetRequired<string>("orgId")), Builders<BsonDocument>.Filter.Eq(request.GetRequired<string>("fieldName"), request.GetRequired<string>("value")));
            return Deserialize<TResult>(await collection.Find(filter).Project(new BsonDocument { { "_id", 1 } }).ToListAsync(cancellationToken).ConfigureAwait(false));
        }

        private static async Task<IEnumerable<TResult>> QueryEntityUtilsByStatusIdsAsync<TResult>(IMongoCollection<BsonDocument> collection, DocumentQueryRequest request, CancellationToken cancellationToken) where TResult : class
        {
            var filter = Builders<BsonDocument>.Filter.And(Builders<BsonDocument>.Filter.Eq("EntityType", request.GetRequired<string>("entityType")), Builders<BsonDocument>.Filter.Eq("OwnerOrganization.Id", request.GetRequired<string>("orgId")), Builders<BsonDocument>.Filter.Or(Builders<BsonDocument>.Filter.Exists("Status", false), Builders<BsonDocument>.Filter.Eq("Status", BsonNull.Value), Builders<BsonDocument>.Filter.Exists("Status.Id", false), Builders<BsonDocument>.Filter.Eq("Status.Id", BsonNull.Value), Builders<BsonDocument>.Filter.In("Status.Id", request.GetRequired<List<string>>("statusIds"))));
            var documents = await collection.Find(filter).Sort(Builders<BsonDocument>.Sort.Ascending("Name")).Limit(Math.Min(request.GetRequired<int>("maxItems"), 5000)).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (typeof(TResult) == typeof(JObject)) return documents.Select(ToJObject).Cast<TResult>().ToList();
            return Deserialize<TResult>(documents);
        }

        private static async Task<IEnumerable<TResult>> QueryEntityUtilsWithEmptyFieldAsync<TResult>(IMongoCollection<BsonDocument> collection, DocumentQueryRequest request, CancellationToken cancellationToken) where TResult : class
        {
            var fieldName = request.GetRequired<string>("fieldName");
            var filter = Builders<BsonDocument>.Filter.And(Builders<BsonDocument>.Filter.Eq("EntityType", request.GetRequired<string>("entityType")), Builders<BsonDocument>.Filter.Eq("OwnerOrganization.Id", request.GetRequired<string>("orgId")), Builders<BsonDocument>.Filter.Or(Builders<BsonDocument>.Filter.Exists(fieldName, false), Builders<BsonDocument>.Filter.Eq(fieldName, BsonNull.Value), Builders<BsonDocument>.Filter.Eq(fieldName, String.Empty)));
            var documents = await collection.Find(filter).Limit(Math.Min(request.GetRequired<int>("maxItems"), 5000)).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (typeof(TResult) == typeof(JObject)) return documents.Select(ToJObject).Cast<TResult>().ToList();
            return Deserialize<TResult>(documents);
        }

        private IMongoCollection<TEntity> GetCollection<TEntity>() where TEntity : class
        {
            MongoBsonSerialization.ConfigureForType(typeof(TEntity));
            var collectionName = _collectionNameResolver.Resolve(_settings.DatabaseName, typeof(TEntity), null);
            return _clientFactory.GetDatabase(_settings.BuildConnectionString(), _settings.DatabaseName).GetCollection<TEntity>(collectionName);
        }

        private IMongoCollection<BsonDocument> GetBsonCollection(string collectionName) => _clientFactory.GetDatabase(_settings.BuildConnectionString(), _settings.DatabaseName).GetCollection<BsonDocument>(collectionName);

        private static UpdateDefinition<TEntity> CreatePatchUpdate<TEntity>(PatchStep step) where TEntity : class
        {
            if (step == null) throw new ArgumentException("Patch request contains a null step.");
            var path = ToMongoPath(step);
            switch (step.Op)
            {
                case PatchOp.Set:
                case PatchOp.Add: return Builders<TEntity>.Update.Set(path, ToBsonValue(step.Value));
                case PatchOp.Remove: return Builders<TEntity>.Update.Unset(path);
                default: throw new NotSupportedException($"Patch operation '{step.Op}' is not supported by the Mongo document client.");
            }
        }

        private static string ToMongoPath(PatchStep step)
        {
            var path = !String.IsNullOrWhiteSpace(step.LogicalPath) ? step.LogicalPath.Trim().TrimStart('/') : step.CosmosPath?.Trim().TrimStart('/').Replace('/', '.');
            if (String.IsNullOrWhiteSpace(path)) throw new ArgumentException("Patch step path is required.");
            if (String.Equals(path, "id", StringComparison.OrdinalIgnoreCase)) return "_id";
            return path;
        }

        private static BsonValue ToBsonValue(JToken value)
        {
            if (value == null || value.Type == JTokenType.Null) return BsonNull.Value;
            return BsonDocument.Parse($"{{\"value\":{value.ToString(Formatting.None)}}}")["value"];
        }

        private static string CreateETag() => Guid.NewGuid().ToString("N");

        private static async Task<IEnumerable<TResult>> QueryEntityUtilsDocumentsAsync<TResult>(IMongoCollection<BsonDocument> collection, DocumentQueryRequest request, CancellationToken cancellationToken) where TResult : class
        {
            var filter = new BsonDocument { { "EntityType", request.GetRequired<string>("entityType") }, { "OwnerOrganization.Id", request.GetRequired<string>("orgId") } };
            if (request.QueryType == DocumentQueryType.EntityUtilsDocumentById) filter.Add("_id", request.GetRequired<string>("entityId"));
            var find = collection.Find(filter);
            if (request.QueryType == DocumentQueryType.EntityUtilsDocumentsByType) find = find.Sort(new BsonDocument("Name", 1));
            if (request.QueryType == DocumentQueryType.EntityUtilsDocumentById) find = find.Limit(1);
            var docs = await find.ToListAsync(cancellationToken).ConfigureAwait(false);
            if (typeof(TResult) == typeof(JObject)) return docs.Select(ToJObject).Cast<TResult>().ToList();
            return Deserialize<TResult>(docs);
        }

        private static async Task<IEnumerable<TResult>> QueryPreparationAsync<TResult>(IMongoCollection<BsonDocument> collection, DocumentQueryRequest request, CancellationToken cancellationToken) where TResult : class
        {
            var match = new BsonDocument { { "EntityType", request.GetRequired<string>("entityType") }, { "OwnerOrganization.Id", request.GetRequired<string>("orgId") } };
            if (request.QueryType == DocumentQueryType.EntityPreparationCandidateById) match.Add("_id", request.GetRequired<string>("entityId"));
            if (request.QueryType == DocumentQueryType.IncompleteEntityPreparationCandidatesByType) match.Add("MasterStatus.IsProductionReady", new BsonDocument("$ne", true));
            var pipeline = new List<BsonDocument> { new BsonDocument("$match", match), new BsonDocument("$sort", new BsonDocument("Name", 1)), new BsonDocument("$project", new BsonDocument { { "_id", 1 }, { "EntityType", 1 }, { "Name", 1 }, { "Key", 1 }, { "Tla", 1 }, { "Description", 1 }, { "Icon", 1 }, { "Category", 1 }, { "IsDraft", 1 }, { "IsDeprecated", 1 }, { "MasterStatus", 1 }, { "ReadinessStatus", 1 }, { "CreationDate", 1 }, { "LastUpdatedDate", 1 }, { "Revision", 1 }, { "ChecklistStatus", 1 }, { "ReadinessChecks", 1 } }) };
            if (request.QueryType == DocumentQueryType.EntityPreparationCandidateById) pipeline.Add(new BsonDocument("$limit", 1));
            else if (request.QueryType == DocumentQueryType.IncompleteEntityPreparationCandidatesByType) pipeline.Add(new BsonDocument("$limit", Math.Min(request.GetRequired<int>("maxItems"), 5000)));
            return Deserialize<TResult>(await collection.Aggregate<BsonDocument>(pipeline).ToListAsync(cancellationToken).ConfigureAwait(false));
        }

        private static async Task<IEnumerable<TResult>> QueryEntityListAsync<TResult>(IMongoCollection<BsonDocument> collection, DocumentQueryRequest request, CancellationToken cancellationToken) where TResult : class
        {
            var clauses = new BsonArray { new BsonDocument("EntityType", request.GetRequired<string>("entityType")), new BsonDocument("$or", new BsonArray { new BsonDocument("IsPublic", true), new BsonDocument("OwnerOrganization.Id", request.GetRequired<string>("orgId")) }) };
            if (!request.GetRequired<bool>("showDeleted")) clauses.Add(new BsonDocument("$or", new BsonArray { new BsonDocument("IsDeleted", new BsonDocument("$exists", false)), new BsonDocument("IsDeleted", false) }));
            if (!request.GetRequired<bool>("showDrafts")) clauses.Add(new BsonDocument("$or", new BsonArray { new BsonDocument("IsDraft", new BsonDocument("$exists", false)), new BsonDocument("IsDraft", false) }));
            if (request.QueryType == DocumentQueryType.EntityListCategories)
            {
                clauses.Add(new BsonDocument("Category", new BsonDocument("$exists", true)));
                clauses.Add(new BsonDocument("Category.Key", new BsonDocument("$exists", true)));
            }
            else
            {
                AddIfPresent(clauses, "Category.Key", request.GetRequired<string>("categoryKey"));
                AddIfPresent(clauses, "Status.Key", request.GetRequired<string>("statusKey"));
                AddIfPresent(clauses, "Labels.Key", request.GetRequired<string>("labelKey"));
                var searchText = request.GetRequired<string>("searchText");
                if (!String.IsNullOrWhiteSpace(searchText)) clauses.Add(new BsonDocument("Name", new BsonRegularExpression(Regex.Escape(searchText), "i")));
            }
            var pipeline = new List<BsonDocument> { new BsonDocument("$match", new BsonDocument("$and", clauses)) };
            if (request.QueryType == DocumentQueryType.EntityListCategories)
            {
                pipeline.Add(new BsonDocument("$group", new BsonDocument("_id", new BsonDocument { { "Id", "$Category.Id" }, { "Key", "$Category.Key" }, { "Text", "$Category.Text" } })));
                pipeline.Add(new BsonDocument("$project", new BsonDocument { { "_id", 0 }, { "Id", "$_id.Id" }, { "Key", "$_id.Key" }, { "Text", "$_id.Text" } }));
                pipeline.Add(new BsonDocument("$sort", new BsonDocument("Text", 1)));
            }
            else
            {
                var orderBy = (OrderByTypes)request.GetRequired<int>("orderBy");
                var sortField = orderBy == OrderByTypes.Rating ? "Stars" : orderBy == OrderByTypes.CreationDate ? "CreationDate" : orderBy == OrderByTypes.LastUpdateDate ? "LastUpdatedDate" : "Name";
                pipeline.Add(new BsonDocument("$sort", new BsonDocument(sortField, request.GetRequired<bool>("descending") ? -1 : 1)));
                var pageIndex = Math.Max(1, request.GetRequired<int>("pageIndex"));
                var pageSize = Math.Max(1, request.GetRequired<int>("pageSize"));
                pipeline.Add(new BsonDocument("$skip", (pageIndex - 1) * pageSize));
                pipeline.Add(new BsonDocument("$limit", pageSize));
                if (request.QueryType == DocumentQueryType.EntityListItems) pipeline.Add(new BsonDocument("$project", new BsonDocument { { "_id", 1 }, { "Icon", 1 }, { "Name", 1 }, { "Key", 1 }, { "IsPublic", 1 }, { "IsDraft", 1 }, { "IsDeleted", 1 }, { "Category", "$Category.Text" }, { "Stars", 1 }, { "RatingsCount", 1 }, { "Labels", 1 }, { "Status", 1 } }));
                else pipeline.Add(new BsonDocument("$project", new BsonDocument { { "_id", 0 }, { "Id", "$_id" }, { "Key", 1 }, { "Text", "$Name" } }));
            }
            return Deserialize<TResult>(await collection.Aggregate<BsonDocument>(pipeline).ToListAsync(cancellationToken).ConfigureAwait(false));
        }

        private static void AddIfPresent(BsonArray clauses, string field, string value)
        {
            if (!String.IsNullOrWhiteSpace(value)) clauses.Add(new BsonDocument(field, value));
        }

        private static JObject ToJObject(BsonDocument document)
        {
            var clone = document.DeepClone().AsBsonDocument;
            if (clone.TryGetValue("_id", out var id))
            {
                clone.Remove("_id");
                clone.InsertAt(0, new BsonElement("id", id));
            }
            return JObject.Parse(clone.ToJson());
        }

        private static IEnumerable<TResult> Deserialize<TResult>(IEnumerable<BsonDocument> documents) where TResult : class => documents.Select(document => BsonSerializer.Deserialize<TResult>(document)).ToList();

        public async Task<TProjection> GetDocumentProjectionByKeyAsync<TProjection>(string entityType, string key, string ownerOrganizationId, bool throwOnNotFound = true, CancellationToken cancellationToken = default) where TProjection : class
        {
            if (String.IsNullOrWhiteSpace(entityType)) throw new ArgumentException("Entity type is required.", nameof(entityType));
            if (String.IsNullOrWhiteSpace(key)) throw new ArgumentException("Document key is required.", nameof(key));
            if (String.IsNullOrWhiteSpace(ownerOrganizationId)) throw new ArgumentException("Owner organization id is required.", nameof(ownerOrganizationId));
            if (!_collectionNameResolver.TryResolve(_settings.DatabaseName, entityType, out var collectionName)) throw new InvalidOperationException($"Could not resolve Mongo collection for entity type '{entityType}'.");

            if (typeof(TProjection) == typeof(JObject))
            {
                var filter = Builders<BsonDocument>.Filter.And(Builders<BsonDocument>.Filter.Eq("EntityType", entityType), Builders<BsonDocument>.Filter.Eq("Key", key.Trim()), Builders<BsonDocument>.Filter.Eq("OwnerOrganization.Id", ownerOrganizationId));
                var document = await GetBsonCollection(collectionName).Find(filter).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                if (document != null) return (TProjection)(object)ToJObject(document);
            }
            else
            {
                var filter = Builders<TProjection>.Filter.And(Builders<TProjection>.Filter.Eq("EntityType", entityType), Builders<TProjection>.Filter.Eq("Key", key.Trim()), Builders<TProjection>.Filter.Eq("OwnerOrganization.Id", ownerOrganizationId));
                var projection = await GetProjectionCollection<TProjection>(entityType).Find(filter).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                if (projection != null) return projection;
            }

            if (throwOnNotFound) throw new RecordNotFoundException(entityType, key);
            return null;
        }

        public async Task<SyncUpsertResult> UpsertDocumentAsync(JObject document, string expectedETag = null, CancellationToken cancellationToken = default)
        {
            if (document == null) throw new ArgumentNullException(nameof(document));
            var id = document.Value<string>("id");
            var entityType = document.Value<string>("EntityType");
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentException("Document id is required.", nameof(document));
            if (String.IsNullOrWhiteSpace(entityType)) throw new ArgumentException("Document EntityType is required.", nameof(document));
            if (!_collectionNameResolver.TryResolve(_settings.DatabaseName, entityType, out var collectionName)) throw new InvalidOperationException($"Could not resolve Mongo collection for entity type '{entityType}'.");

            var bson = BsonDocument.Parse(document.ToString(Formatting.None));
            bson.Remove("id");
            bson["_id"] = id;
            bson.Remove("_etag");
            var newETag = CreateETag();
            bson["ETag"] = newETag;

            var filter = Builders<BsonDocument>.Filter.And(Builders<BsonDocument>.Filter.Eq("_id", id), Builders<BsonDocument>.Filter.Eq("EntityType", entityType));
            if (!String.IsNullOrWhiteSpace(expectedETag)) filter &= Builders<BsonDocument>.Filter.Eq("ETag", expectedETag);

            var result = await GetBsonCollection(collectionName).ReplaceOneAsync(filter, bson, new ReplaceOptions { IsUpsert = String.IsNullOrWhiteSpace(expectedETag) }, cancellationToken).ConfigureAwait(false);
            if (!String.IsNullOrWhiteSpace(expectedETag) && result.MatchedCount == 0) throw new ContentModifiedException { EntityType = entityType, Id = id };

            return new SyncUpsertResult { Id = id, ETag = newETag, StatusCode = result.UpsertedId != null ? 201 : 200 };
        }

        public async Task<IEntityBase> GetDocumentAsync(Type entityType, string entityTypeName, string id, bool throwOnNotFound = true, CancellationToken cancellationToken = default)
        {
            if (entityType == null) throw new ArgumentNullException(nameof(entityType));
            if (!typeof(IEntityBase).IsAssignableFrom(entityType)) throw new ArgumentException($"Type '{entityType.FullName}' does not implement {nameof(IEntityBase)}.", nameof(entityType));
            if (String.IsNullOrWhiteSpace(entityTypeName)) throw new ArgumentException("Entity type name is required.", nameof(entityTypeName));
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentException("Document id is required.", nameof(id));
            if (!_collectionNameResolver.TryResolve(_settings.DatabaseName, entityTypeName, out var collectionName))
                throw new InvalidOperationException($"Could not resolve Mongo collection for entity type '{entityTypeName}'.");

            MongoBsonSerialization.ConfigureForType(entityType);

            var filter = Builders<BsonDocument>.Filter.And(
                Builders<BsonDocument>.Filter.Eq("_id", id),
                Builders<BsonDocument>.Filter.Eq("EntityType", entityTypeName));

            var document = await GetBsonCollection(collectionName).Find(filter).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (document == null)
            {
                if (throwOnNotFound) throw new RecordNotFoundException(entityTypeName, id);
                return null;
            }

            var entity = BsonSerializer.Deserialize(document, entityType) as IEntityBase;
            if (entity == null) throw new InvalidOperationException($"Could not deserialize Mongo document '{id}' as '{entityType.FullName}'.");
            return entity;
        }

        public async Task<TProjection> GetDocumentProjectionAsync<TProjection>(string id, bool throwOnNotFound = true, CancellationToken cancellationToken = default)
          where TProjection : class
        {
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentException("Document id is required.", nameof(id));

            if (typeof(TProjection) == typeof(JObject))
            {
                var collectionName = _collectionNameResolver.GetFallback(_settings.DatabaseName);
                var document = await GetBsonCollection(collectionName)
                    .Find(Builders<BsonDocument>.Filter.Eq("_id", id))
                    .FirstOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (document == null)
                {
                    if (throwOnNotFound) throw new RecordNotFoundException(typeof(TProjection).Name, id);
                    return null;
                }

                return (TProjection)(object)ToJObject(document);
            }

            var projection = await GetProjectionCollection<TProjection>()
                .Find(Builders<TProjection>.Filter.Eq("_id", id))
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);

            if (projection == null && throwOnNotFound)
                throw new RecordNotFoundException(typeof(TProjection).Name, id);

            return projection;
        }

        public async Task<TProjection> GetDocumentProjectionAsync<TProjection>(string entityType, string id, bool throwOnNotFound = true, CancellationToken cancellationToken = default)
            where TProjection : class
        {
            if (String.IsNullOrWhiteSpace(entityType)) throw new ArgumentException("Entity type is required.", nameof(entityType));
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentException("Document id is required.", nameof(id));

            if (typeof(TProjection) == typeof(JObject))
            {
                if (!_collectionNameResolver.TryResolve(_settings.DatabaseName, entityType, out var collectionName))
                    throw new InvalidOperationException($"Could not resolve Mongo collection for entity type '{entityType}'.");

                var filter = Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.Eq("_id", id),
                    Builders<BsonDocument>.Filter.Eq("EntityType", entityType));

                var document = await GetBsonCollection(collectionName)
                    .Find(filter)
                    .FirstOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (document == null)
                {
                    if (throwOnNotFound) throw new RecordNotFoundException(entityType, id);
                    return null;
                }

                return (TProjection)(object)ToJObject(document);
            }

            var typedFilter = Builders<TProjection>.Filter.And(
                Builders<TProjection>.Filter.Eq("_id", id),
                Builders<TProjection>.Filter.Eq("EntityType", entityType));

            var projection = await GetProjectionCollection<TProjection>(entityType)
                .Find(typedFilter)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);

            if (projection == null && throwOnNotFound)
                throw new RecordNotFoundException(entityType, id);

            return projection;
        }

        public async Task<IEnumerable<TProjection>> GetDocumentProjectionsAsync<TProjection>(string entityType, Expression<Func<TProjection, bool>> query, CancellationToken cancellationToken = default)
            where TProjection : class
        {
            if (String.IsNullOrWhiteSpace(entityType)) throw new ArgumentException("Entity type is required.", nameof(entityType));
            if (query == null) throw new ArgumentNullException(nameof(query));

            var filter = Builders<TProjection>.Filter.And(
                Builders<TProjection>.Filter.Eq("EntityType", entityType),
                Builders<TProjection>.Filter.Where(query));

            return await GetProjectionCollection<TProjection>(entityType)
                .Find(filter)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        private IMongoCollection<TProjection> GetProjectionCollection<TProjection>()
            where TProjection : class
        {
            EnsureProjectionClassMap<TProjection>();
            var collectionName = _collectionNameResolver.GetFallback(_settings.DatabaseName);
            return _clientFactory
                .GetDatabase(_settings.BuildConnectionString(), _settings.DatabaseName)
                .GetCollection<TProjection>(collectionName);
        }

        private IMongoCollection<TProjection> GetProjectionCollection<TProjection>(string entityType)
            where TProjection : class
        {
            EnsureProjectionClassMap<TProjection>();
            if (!_collectionNameResolver.TryResolve(_settings.DatabaseName, entityType, out var collectionName))
                throw new InvalidOperationException($"Could not resolve Mongo collection for entity type '{entityType}'.");

            return _clientFactory
                .GetDatabase(_settings.BuildConnectionString(), _settings.DatabaseName)
                .GetCollection<TProjection>(collectionName);
        }

        private static void EnsureProjectionClassMap<TProjection>()
            where TProjection : class
        {
            BsonClassMap.TryRegisterClassMap<TProjection>(classMap =>
            {
                classMap.AutoMap();
                classMap.SetIgnoreExtraElements(true);
            });
        }

        public async Task<TProjection> GetOwnedDocumentProjectionAsync<TProjection>(string id, string ownerOrganizationId, bool throwOnNotFound = true, CancellationToken cancellationToken = default) where TProjection : class
        {
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentException("Document id is required.", nameof(id));
            if (String.IsNullOrWhiteSpace(ownerOrganizationId)) throw new ArgumentException("Owner organization id is required.", nameof(ownerOrganizationId));

            var collectionName = _collectionNameResolver.GetFallback(_settings.DatabaseName);
            if (typeof(TProjection) == typeof(JObject))
            {
                var filter = Builders<BsonDocument>.Filter.And(Builders<BsonDocument>.Filter.Eq("_id", id.Trim()), Builders<BsonDocument>.Filter.Eq("OwnerOrganization.Id", ownerOrganizationId));
                var document = await GetBsonCollection(collectionName).Find(filter).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                if (document != null) return (TProjection)(object)ToJObject(document);
            }
            else
            {
                var filter = Builders<TProjection>.Filter.And(Builders<TProjection>.Filter.Eq("_id", id.Trim()), Builders<TProjection>.Filter.Eq("OwnerOrganization.Id", ownerOrganizationId));
                var projection = await GetProjectionCollection<TProjection>().Find(filter).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                if (projection != null) return projection;
            }

            if (throwOnNotFound) throw new RecordNotFoundException(typeof(TProjection).Name, id);
            return null;
        }
    }
}
