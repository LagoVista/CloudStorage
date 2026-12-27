using LagoVista.CloudStorage.Interfaces;
using LagoVista.CloudStorage.Storage.ConnectionSettings;
using LagoVista.Core.Attributes;
using LagoVista.Core.Interfaces;
using LagoVista.Core.Models;
using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.CloudStorage.Storage.StorageProviders.Mongo
{
    // Source-side selection index. This collection is never itself replicated.
    // RecordType denotes the provider lane; CollectionName identifies its logical entity type.
    public sealed class TrackedReplicationEntities
    {
        public const string Collection = "TrackedReplicationEntities";
        public const string EntityBase = "EntityBase";
        public const string MediaResource = "MediaResource";
        public const string MediaLibrary = "MediaLibrary";
        // Both media document types have [CollectionName("MediaResources")].
        public const string MediaCollection = "MediaResources";
        private readonly IConfiguration _configuration;
        private readonly IMongoStorageClientFactory _factory;
        private readonly IApplicationDataStorageSettings _application;
        private readonly IMongoDocumentStorageConnectionSettings _documents;
        private readonly SemaphoreSlim _indexGate = new SemaphoreSlim(1, 1);
        private volatile bool _indexesReady;

        public TrackedReplicationEntities(IMongoStorageClientFactory factory,
            IConfiguration configuration = null, IApplicationDataStorageSettings application = null,
            IMongoDocumentStorageConnectionSettings documents = null)
        {
            _factory = factory;
            _configuration = configuration;
            _application = application;
            _documents = documents;
        }

        public bool IsSource(string organizationId) =>
            !String.IsNullOrWhiteSpace(organizationId) &&
            String.Equals(_configuration?["DefinitionRelease:Mode"], "Exporter", StringComparison.OrdinalIgnoreCase) &&
            String.Equals(_configuration?["DefinitionRelease:DevOrganizationId"], organizationId, StringComparison.Ordinal);

        private IMongoCollection<BsonDocument> Rows() =>
            _factory.GetDatabase(_application.BuildConnectionString(), _application.DatabaseName)
                .GetCollection<BsonDocument>(Collection);

        public IMongoCollection<BsonDocument> MediaDocuments() =>
            _factory.GetDatabase(_documents.BuildConnectionString(), _documents.DatabaseName)
                .GetCollection<BsonDocument>(MediaCollection);

        private async Task EnsureIndexesAsync()
        {
            if (_indexesReady) return;
            await _indexGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_indexesReady) return;
                await CreateIndexesAsync().ConfigureAwait(false);
                _indexesReady = true;
            }
            finally { _indexGate.Release(); }
        }

        private async Task CreateIndexesAsync()
        {
            var index = Builders<BsonDocument>.IndexKeys;
            await Rows().Indexes.CreateManyAsync(new[] {
                new CreateIndexModel<BsonDocument>(
                    index.Ascending("OrganizationId").Ascending("RecordType").Ascending("CollectionName").Ascending("RecordId"),
                    new CreateIndexOptions { Unique = true, Name = "tracked_identity" }),
                new CreateIndexModel<BsonDocument>(
                    index.Ascending("OrganizationId").Ascending("RecordType").Ascending("CollectionName").Ascending("LastUpdatedDate"),
                    new CreateIndexOptions { Name = "tracked_delta" })
            }).ConfigureAwait(false);
        }

        public static BsonDocument Scope(string org, string recordType, string collection) =>
            new BsonDocument("OrganizationId", org).Add("RecordType", recordType).Add("CollectionName", collection);

        public static BsonDocument Identity(string org, string recordType, string collection, string id) =>
            Scope(org, recordType, collection).Add("RecordId", id);

        public static BsonDocument Selection(string org, string recordType, string collection,
            DateTimeOffset? since = null, DateTimeOffset? until = null, string[] ids = null)
        {
            var filter = Scope(org, recordType, collection);
            if (since.HasValue || until.HasValue)
            {
                var dates = new BsonDocument();
                if (since.HasValue) dates.Add("$gte", new BsonDateTime(since.Value.UtcDateTime));
                if (until.HasValue) dates.Add("$lt", new BsonDateTime(until.Value.UtcDateTime));
                filter.Add("LastUpdatedDate", dates);
            }
            if (ids != null && ids.Length > 0) filter.Add("RecordId", new BsonDocument("$in", new BsonArray(ids)));
            return filter;
        }

        // The timestamp is the source tracking event, not the business entity's audit timestamp.
        // Existing registrations do not bump the clock. The unique index resolves concurrent first registration.
        public async Task<bool> RegisterAsync(string org, string recordType, string collection, string id, CancellationToken ct = default)
        {
            if (!IsSource(org) || String.IsNullOrWhiteSpace(id)) return false;
            await EnsureIndexesAsync().ConfigureAwait(false);
            var key = Identity(org, recordType, collection, id);
            try
            {
                var result = await Rows().UpdateOneAsync(key,
                    new BsonDocument("$setOnInsert", new BsonDocument("LastUpdatedDate", new BsonDateTime(DateTime.UtcNow))),
                    new UpdateOptions { IsUpsert = true }, ct).ConfigureAwait(false);
                return result.UpsertedId != null;
            }
            catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                return false;
            }
        }

        // Touch is deliberately not an upsert. A save cannot enroll an unselected record.
        public async Task<bool> TouchAsync(string org, string recordType, string collection, string id, CancellationToken ct = default)
        {
            if (!IsSource(org) || String.IsNullOrWhiteSpace(id)) return false;
            await EnsureIndexesAsync().ConfigureAwait(false);
            var result = await Rows().UpdateOneAsync(Identity(org, recordType, collection, id),
                new BsonDocument("$max", new BsonDocument("LastUpdatedDate", new BsonDateTime(DateTime.UtcNow))),
                cancellationToken: ct).ConfigureAwait(false);
            return result.MatchedCount > 0;
        }

        // No mutation in inventory/preview; index creation occurs on the registration/write path.
        public async Task<IReadOnlyList<BsonDocument>> ReadAsync(string org, string recordType, string collection,
            DateTimeOffset? since = null, DateTimeOffset? until = null, string[] ids = null, CancellationToken ct = default)
        {
            if (!IsSource(org)) return Array.Empty<BsonDocument>();
            var filter = Selection(org, recordType, collection, since, until, ids);
            return await Rows().Find(filter).Project<BsonDocument>(
                new BsonDocument("_id", 0).Add("RecordId", 1).Add("LastUpdatedDate", 1)).ToListAsync(ct).ConfigureAwait(false);
        }

        public async Task<string[]> DiscoverAsync(string org, string recordType, CancellationToken ct = default)
        {
            if (!IsSource(org)) return Array.Empty<string>();
            using var cursor = await Rows().DistinctAsync<string>("CollectionName",
                new BsonDocument("OrganizationId", org).Add("RecordType", recordType), cancellationToken: ct).ConfigureAwait(false);
            return (await cursor.ToListAsync(ct).ConfigureAwait(false)).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        }

        public static string StringValue(BsonDocument document, string field)
        {
            var value = document?.GetValue(field, BsonNull.Value);
            return value != null && value.IsString ? value.AsString : null;
        }

        public static string HeaderId(BsonDocument document, string field)
        {
            var value = document?.GetValue(field, BsonNull.Value);
            return value != null && value.IsBsonDocument ? StringValue(value.AsBsonDocument, "Id") : null;
        }

        public static BsonDocument MediaScope(string org, string type, string id) =>
            new BsonDocument("OwnerOrganization.Id", org).Add("EntityType", type).Add("_id", id);

        private Task<BsonDocument> ReadMediaAsync(string org, string type, string id, CancellationToken ct) =>
            MediaDocuments().Find(MediaScope(org, type, id)).Project<BsonDocument>(
                new BsonDocument("_id", 1).Add("MediaLibrary", 1).Add("MimeType", 1).Add("ResourceType", 1)
                    .Add("ContentSize", 1)).FirstOrDefaultAsync(ct);

        private async Task RegisterLibraryAsync(string org, BsonDocument resource, MediaTrackingResult result, CancellationToken ct)
        {
            var library = HeaderId(resource, "MediaLibrary");
            if (String.IsNullOrWhiteSpace(library)) return;
            if (await ReadMediaAsync(org, MediaLibrary, library, ct).ConfigureAwait(false) == null)
            {
                result.MissingLibraries.Add(library);
                return;
            }
            await RegisterAsync(org, EntityBase, MediaLibrary, library, ct).ConfigureAwait(false);
            result.Libraries.Add(library);
        }

        // Only actual references resolving to a source-owned MediaResource are enrolled.
        // This is the AppTrex attachment-selection policy, not a global replication eligibility rule.
        public async Task<MediaTrackingResult> RegisterAttachmentsAsync(string org, BsonDocument record, CancellationToken ct = default, Type recordClrType = null)
        {
            var result = new MediaTrackingResult();
            if (!IsSource(org)) return result;
            foreach (var id in MediaAttachmentReferences.Ids(record, recordClrType))
            {
                var resource = await ReadMediaAsync(org, MediaResource, id, ct).ConfigureAwait(false);
                if (resource == null) { result.MissingMedia.Add(id); continue; }
                var mime = StringValue(resource, "MimeType") ?? "";
                var resourceKind = HeaderId(resource, "ResourceType") ?? "";
                if (!String.Equals(_configuration?["DefinitionRelease:TrackVideoMedia"], "true", StringComparison.OrdinalIgnoreCase) &&
                    (mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(resourceKind, "video", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(resourceKind, "rawvideo", StringComparison.OrdinalIgnoreCase)))
                {
                    result.ExcludedVideos.Add(id);
                    continue;
                }
                await RegisterAsync(org, EntityBase, MediaResource, id, ct).ConfigureAwait(false);
                result.Media.Add(id);
                var size = resource.GetValue("ContentSize", BsonNull.Value);
                if (size.IsNumeric) result.ContentSizes[id] = size.ToInt64();
                await RegisterLibraryAsync(org, resource, result, ct).ConfigureAwait(false);
            }
            return result;
        }

        public async Task<MediaTrackingResult> RecordSavedAsync(string org, string recordType, string collection, string id,
            BsonDocument record, CancellationToken ct = default, Type recordClrType = null)
        {
            var result = new MediaTrackingResult();
            if (!IsSource(org)) return result;
            var tracked = await TouchAsync(org, recordType, collection, id, ct).ConfigureAwait(false);
            if (recordType == EntityBase && collection == MediaResource)
            {
                if (tracked) await RegisterLibraryAsync(org, record, result, ct).ConfigureAwait(false);
                return result;
            }
            if (recordType == EntityBase && collection == MediaLibrary) return result;
            return await RegisterAttachmentsAsync(org, record, ct, recordClrType).ConfigureAwait(false);
        }
    }

    public sealed class MediaTrackingResult
    {
        public HashSet<string> Media { get; } = new HashSet<string>(StringComparer.Ordinal);
        public HashSet<string> Libraries { get; } = new HashSet<string>(StringComparer.Ordinal);
        public HashSet<string> MissingMedia { get; } = new HashSet<string>(StringComparer.Ordinal);
        public HashSet<string> MissingLibraries { get; } = new HashSet<string>(StringComparer.Ordinal);
        public HashSet<string> ExcludedVideos { get; } = new HashSet<string>(StringComparer.Ordinal);
        public Dictionary<string, long> ContentSizes { get; } = new Dictionary<string, long>(StringComparer.Ordinal);
        public int MediaCount => Media.Count;
        public int LibraryCount => Libraries.Count;
        public long EstimatedBytes => ContentSizes.Values.Sum();
        public void Merge(MediaTrackingResult other)
        {
            Media.UnionWith(other.Media); Libraries.UnionWith(other.Libraries);
            MissingMedia.UnionWith(other.MissingMedia); MissingLibraries.UnionWith(other.MissingLibraries);
            ExcludedVideos.UnionWith(other.ExcludedVideos);
            foreach (var item in other.ContentSizes) ContentSizes[item.Key] = item.Value;
        }
    }

    public static class MediaAttachmentReferences
    {
        // Known attachment field shapes shared by EntityBase and the relational product catalog.
        // Explicit typed MediaResource headers also work in new/nested fields.
        private static readonly HashSet<string> AttachmentFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AvatarImage", "HeroImage", "EditorialImages", "LandscapeVideoBackground", "PortraitVideoBackground",
            "ImageResource", "ThumbnailImageResource", "SampleArtifactDocument", "CanonicalSystemRecord",
            "Image", "Images", "MediaResource", "MediaResources", "MediaResourceId", "MediaResourceIds"
        };

        private sealed class AttachmentProperty
        {
            public Type Type { get; set; }
            public bool IsMedia { get; set; }
        }

        private static readonly ConcurrentDictionary<Type, Dictionary<string, AttachmentProperty>> Properties =
            new ConcurrentDictionary<Type, Dictionary<string, AttachmentProperty>>();
        private static readonly Lazy<Dictionary<string, Type>> EntityTypes = new Lazy<Dictionary<string, Type>>(() =>
            AppDomain.CurrentDomain.GetAssemblies().SelectMany(LoadedTypes)
                .Where(t => typeof(IEntityBase).IsAssignableFrom(t) && !t.IsAbstract)
                .GroupBy(t => t.Name, StringComparer.Ordinal).Where(g => g.Count() == 1)
                .ToDictionary(g => g.Key, g => g.Single(), StringComparer.Ordinal));

        private static IEnumerable<Type> LoadedTypes(Assembly assembly)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t != null); }
        }

        private static Type ItemType(Type type)
        {
            if (type == null || type == typeof(string)) return type;
            if (type.IsArray) return type.GetElementType();
            var sequence = type.GetInterfaces().Concat(new[] { type }).FirstOrDefault(t =>
                t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IEnumerable<>));
            return sequence?.GetGenericArguments()[0] ?? type;
        }

        private static Dictionary<string, AttachmentProperty> PropertyMap(Type model) =>
            Properties.GetOrAdd(model, t => t.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(p => p.GetIndexParameters().Length == 0).GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g =>
                {
                    var p = g.First();
                    var element = ItemType(p.PropertyType);
                    return new AttachmentProperty
                    {
                        Type = element,
                        IsMedia = element?.Name == "ImageEntityHeader" ||
                            p.GetCustomAttributes<FormFieldAttribute>(true).Any(a => a.FieldType == FieldTypes.FileUpload)
                    };
                }, StringComparer.OrdinalIgnoreCase));

        public static string[] Ids(BsonDocument document, Type modelType = null)
        {
            if (modelType == null)
            {
                var entity = TrackedReplicationEntities.StringValue(document, "EntityType");
                if (!String.IsNullOrWhiteSpace(entity)) EntityTypes.Value.TryGetValue(entity, out modelType);
            }
            var found = new HashSet<string>(StringComparer.Ordinal);
            Visit(document, false, found, modelType);
            return found.OrderBy(x => x, StringComparer.Ordinal).ToArray();
        }

        private static void Visit(BsonValue value, bool attachment, HashSet<string> found, Type modelType)
        {
            if (value == null || value.IsBsonNull) return;
            if (value.IsBsonArray)
            {
                foreach (var item in value.AsBsonArray) Visit(item, attachment, found, modelType);
                return;
            }
            if (value.IsBsonDocument)
            {
                var doc = value.AsBsonDocument;
                var type = TrackedReplicationEntities.StringValue(doc, "EntityType");
                var id = TrackedReplicationEntities.StringValue(doc, "Id");
                if ((attachment || String.Equals(type, TrackedReplicationEntities.MediaResource, StringComparison.OrdinalIgnoreCase))
                    && !String.IsNullOrWhiteSpace(id))
                {
                    found.Add(id);
                    return;
                }
                var properties = modelType == null ? null : PropertyMap(modelType);
                foreach (var field in doc)
                {
                    AttachmentProperty property = null;
                    properties?.TryGetValue(field.Name, out property);
                    Visit(field.Value, AttachmentFields.Contains(field.Name) || property?.IsMedia == true, found, property?.Type);
                }
            }
            else if (attachment && value.IsString && Guid.TryParse(value.AsString, out _))
                found.Add(value.AsString);
        }
    }
}
