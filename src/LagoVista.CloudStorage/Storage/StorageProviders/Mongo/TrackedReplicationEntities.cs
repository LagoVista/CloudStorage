using LagoVista.CloudStorage.Interfaces;
using LagoVista.CloudStorage.Storage.ConnectionSettings;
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
        private readonly Lazy<Task> _indexes;

        public TrackedReplicationEntities(IMongoStorageClientFactory factory,
            IConfiguration configuration = null, IApplicationDataStorageSettings application = null,
            IMongoDocumentStorageConnectionSettings documents = null)
        {
            _factory = factory;
            _configuration = configuration;
            _application = application;
            _documents = documents;
            _indexes = new Lazy<Task>(CreateIndexesAsync);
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
            await _indexes.Value.ConfigureAwait(false);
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
            await _indexes.Value.ConfigureAwait(false);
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
            MediaDocuments().Find(MediaScope(org, type, id)).FirstOrDefaultAsync(ct);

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
        public async Task<MediaTrackingResult> RegisterAttachmentsAsync(string org, BsonDocument record, CancellationToken ct = default)
        {
            var result = new MediaTrackingResult();
            if (!IsSource(org)) return result;
            foreach (var id in MediaAttachmentReferences.Ids(record))
            {
                var resource = await ReadMediaAsync(org, MediaResource, id, ct).ConfigureAwait(false);
                if (resource == null) { result.MissingMedia.Add(id); continue; }
                var mime = StringValue(resource, "MimeType") ?? "";
                var resourceKind = HeaderId(resource, "ResourceType") ?? "";
                if (mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(resourceKind, "video", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(resourceKind, "rawvideo", StringComparison.OrdinalIgnoreCase))
                {
                    result.ExcludedVideos.Add(id);
                    continue;
                }
                await RegisterAsync(org, EntityBase, MediaResource, id, ct).ConfigureAwait(false);
                result.Media.Add(id);
                await RegisterLibraryAsync(org, resource, result, ct).ConfigureAwait(false);
            }
            return result;
        }

        public async Task<MediaTrackingResult> RecordSavedAsync(string org, string recordType, string collection, string id,
            BsonDocument record, CancellationToken ct = default)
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
            return await RegisterAttachmentsAsync(org, record, ct).ConfigureAwait(false);
        }
    }

    public sealed class MediaTrackingResult
    {
        public HashSet<string> Media { get; } = new HashSet<string>(StringComparer.Ordinal);
        public HashSet<string> Libraries { get; } = new HashSet<string>(StringComparer.Ordinal);
        public HashSet<string> MissingMedia { get; } = new HashSet<string>(StringComparer.Ordinal);
        public HashSet<string> MissingLibraries { get; } = new HashSet<string>(StringComparer.Ordinal);
        public HashSet<string> ExcludedVideos { get; } = new HashSet<string>(StringComparer.Ordinal);
        public void Merge(MediaTrackingResult other)
        {
            Media.UnionWith(other.Media); Libraries.UnionWith(other.Libraries);
            MissingMedia.UnionWith(other.MissingMedia); MissingLibraries.UnionWith(other.MissingLibraries);
            ExcludedVideos.UnionWith(other.ExcludedVideos);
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

        public static string[] Ids(BsonDocument document)
        {
            var found = new HashSet<string>(StringComparer.Ordinal);
            Visit(document, false, found);
            return found.OrderBy(x => x, StringComparer.Ordinal).ToArray();
        }

        private static void Visit(BsonValue value, bool attachment, HashSet<string> found)
        {
            if (value == null || value.IsBsonNull) return;
            if (value.IsBsonArray)
            {
                foreach (var item in value.AsBsonArray) Visit(item, attachment, found);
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
                foreach (var field in doc)
                    Visit(field.Value, AttachmentFields.Contains(field.Name), found);
            }
            else if (attachment && value.IsString && Guid.TryParse(value.AsString, out _))
                found.Add(value.AsString);
        }
    }
}
