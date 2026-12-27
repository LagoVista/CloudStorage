using LagoVista.Core;
using LagoVista.Core.Models;
using MongoDB.Bson;
using MongoDB.Driver;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.CloudStorage.Storage.StorageProviders.Mongo
{
    /// <summary>Trusted, opt-in collection configuration. An empty RecordIds list scopes to the entire configured organization.
    /// ExcludedFields are top-level BSON field names, owned by the destination.</summary>
    public sealed class ApplicationDataReplicationManifest : IApplicationDataRecord
    {
        public NormalizedId32 Id { get; set; }
        public EntityHeader Organization { get; set; }
        public UtcTimestamp CreationDate { get; set; }
        public UtcTimestamp LastUpdatedDate { get; set; }
        public string CollectionName { get; set; }
        public bool Enabled { get; set; }
        public string[] RecordIds { get; set; } = Array.Empty<string>();
        public string[] ExcludedFields { get; set; } = Array.Empty<string>(); // Legacy persisted property; ignored.
        public DateTimeOffset? LastSyncDate { get; set; }
    }

    public sealed class ApplicationDataReplicationResult
    {
        public string CollectionName { get; internal set; }
        public bool IsPreview { get; internal set; }
        public List<string> Created { get; } = new List<string>();
        public List<string> Updated { get; } = new List<string>();
        public List<string> Unchanged { get; } = new List<string>();
        public List<string> DestinationOnly { get; } = new List<string>();
        public Dictionary<string, string> Failed { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
    }

    // The source's UTC clock defines a half-open window [lastSync, sourceTime).
    // Missing dates are the Unix epoch. No destination values determine eligibility.
    public static class DateDrivenReplication
    {
        public static readonly DateTimeOffset Epoch = DateTimeOffset.FromUnixTimeSeconds(0);

        public static DateTimeOffset CaptureSourceTime() =>
            DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        public static DateTimeOffset Timestamp(BsonDocument row)
        {
            var value = row.GetValue("LastUpdatedDate", BsonNull.Value);
            if (value.IsBsonNull || (value.IsString && String.IsNullOrWhiteSpace(value.AsString))) return Epoch;
            if (value.IsBsonDateTime) return new DateTimeOffset(value.ToUniversalTime());
            return DateTimeOffset.Parse(value.AsString, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal).ToUniversalTime();
        }

        public static BsonDocument Window(DateTimeOffset since, DateTimeOffset until)
        {
            // Both native BSON dates and the platform's canonical UTC timestamp strings are stored.
            var lower = UtcTimestamp.FromDateTime(since.UtcDateTime).ToString();
            var upper = UtcTimestamp.FromDateTime(until.UtcDateTime).ToString();
            var alternatives = new BsonArray {
                new BsonDocument("LastUpdatedDate", new BsonDocument("$gte", new BsonDateTime(since.UtcDateTime)).Add("$lt", new BsonDateTime(until.UtcDateTime))),
                new BsonDocument("LastUpdatedDate", new BsonDocument("$gte", lower).Add("$lt", upper))
            };
            if (since <= Epoch && Epoch < until)
            {
                alternatives.Add(new BsonDocument("LastUpdatedDate", BsonNull.Value));
                alternatives.Add(new BsonDocument("LastUpdatedDate", ""));
            }
            return new BsonDocument("$or", alternatives);
        }

        public static BsonDocument And(params BsonDocument[] filters) =>
            new BsonDocument("$and", new BsonArray(filters));

        public static BsonDocument Ids(IEnumerable<string> ids) =>
            new BsonDocument("_id", new BsonDocument("$in", new BsonArray(ids)));

        public static ApplicationDataReplicationResult Plan(string collection, IEnumerable<BsonDocument> source,
            IEnumerable<BsonDocument> destination)
        {
            var result = new ApplicationDataReplicationResult { CollectionName = collection, IsPreview = true };
            var existing = destination.Select(x => x["_id"]).ToHashSet();
            foreach (var row in source)
                (existing.Contains(row["_id"]) ? result.Updated : result.Created).Add(row["_id"].AsString);
            return result;
        }

        public static BsonDocument Copy(BsonDocument source, BsonDocument owner, BsonDocument user, string ownershipField = null)
        {
            var copy = (BsonDocument)source.DeepClone();
            var ownership = ownershipField ?? (copy.Contains("OwnerOrganization") ? "OwnerOrganization" : "Organization");
            if (copy.Contains(ownership)) copy[ownership] = owner.DeepClone();
            if (user != null)
                foreach (var name in new[] { "CreatedBy", "LastUpdatedBy", "CreatedByUser", "LastUpdatedByUser" })
                    if (copy.Contains(name)) copy[name] = user.DeepClone();
            return copy;
        }

        public static BsonDocument Header(EntityHeader header) =>
            new BsonDocument("Id", header.Id).Add("Text", header.Text ?? "");

        public static async Task<ApplicationDataReplicationResult> ApplyAsync(string name,
            IMongoCollection<BsonDocument> collection, BsonDocument scope, IEnumerable<BsonDocument> source,
            BsonDocument owner, BsonDocument user, CancellationToken ct)
        {
            var result = new ApplicationDataReplicationResult { CollectionName = name };
            foreach (var row in source)
            {
                ct.ThrowIfCancellationRequested();
                var id = row["_id"].AsString;
                try
                {
                    var written = await collection.ReplaceOneAsync(And(scope, new BsonDocument("_id", id)),
                        Copy(row, owner, user, "Organization"), new ReplaceOptions { IsUpsert = true }, ct);
                    (written.UpsertedId != null ? result.Created : result.Updated).Add(id);
                }
                catch (MongoException ex) { result.Failed[id] = ex is MongoWriteException write ? $"mongo_write_{write.WriteError?.Code}" : ex.GetType().Name; }
            }
            return result;
        }
    }

    public sealed class MongoApplicationDataReplication
    {
        private readonly IMongoDatabase _source, _destination;
        private readonly string _sourceOrganizationId;
        private readonly BsonDocument _destinationOrganization;

        public MongoApplicationDataReplication(IMongoDatabase source, IMongoDatabase destination,
            string sourceOrganizationId, BsonDocument destinationOrganization)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _destination = destination ?? throw new ArgumentNullException(nameof(destination));
            _sourceOrganizationId = sourceOrganizationId;
            _destinationOrganization = destinationOrganization;
            if (ReferenceEquals(source.Client, destination.Client) && source.DatabaseNamespace.Equals(destination.DatabaseNamespace))
                throw new ArgumentException("Replication requires separate source and destination databases.");
        }

        public static BsonDocument Scope(string organizationId, string[] recordIds)
        {
            var filter = new BsonDocument("Organization.Id", organizationId);
            if (recordIds?.Length > 0) filter["_id"] = new BsonDocument("$in", new BsonArray(recordIds));
            return filter;
        }

        private static void Validate(ApplicationDataReplicationManifest manifest)
        {
            if (manifest == null || String.IsNullOrWhiteSpace(manifest.CollectionName) ||
                manifest.CollectionName.StartsWith("system.", StringComparison.OrdinalIgnoreCase) ||
                manifest.CollectionName == nameof(ApplicationDataReplicationManifest))
                throw new ArgumentException("An eligible collection is required.");
        }

        public static async Task<IReadOnlyList<BsonDocument>> ReadSourceAsync(IMongoDatabase source,
            string sourceOrganizationId, ApplicationDataReplicationManifest manifest, CancellationToken cancellationToken = default)
        {
            Validate(manifest);
            if (!manifest.Enabled) return Array.Empty<BsonDocument>();
            return await source.GetCollection<BsonDocument>(manifest.CollectionName)
                .Find(Scope(sourceOrganizationId, manifest.RecordIds)).ToListAsync(cancellationToken);
        }

        public async Task<ApplicationDataReplicationResult> ReplicateAsync(ApplicationDataReplicationManifest manifest,
            CancellationToken cancellationToken = default)
        {
            Validate(manifest);
            if (!manifest.Enabled) return new ApplicationDataReplicationResult();
            var until = DateDrivenReplication.CaptureSourceTime();
            var rows = await _source.GetCollection<BsonDocument>(manifest.CollectionName)
                .Find(DateDrivenReplication.And(Scope(_sourceOrganizationId, manifest.RecordIds),
                    DateDrivenReplication.Window(manifest.LastSyncDate ?? DateDrivenReplication.Epoch, until))).ToListAsync(cancellationToken);
            var result = await DateDrivenReplication.ApplyAsync(manifest.CollectionName,
                _destination.GetCollection<BsonDocument>(manifest.CollectionName),
                Scope(_destinationOrganization["Id"].AsString, manifest.RecordIds), rows,
                _destinationOrganization, null, cancellationToken);
            if (result.Failed.Count == 0) manifest.LastSyncDate = until;
            return result;
        }

        private static IReadOnlyList<BsonDocument> Scoped(IEnumerable<BsonDocument> rows, string org, string[] ids) =>
            rows.Where(row => row["Organization"]["Id"] == org &&
                (ids == null || ids.Length == 0 || ids.Contains(row["_id"].AsString))).ToArray();

        public static Task<ApplicationDataReplicationResult> PreviewSnapshotAsync(ApplicationDataReplicationManifest manifest,
            IReadOnlyList<BsonDocument> source, string sourceOrganizationId, IReadOnlyList<BsonDocument> destination,
            BsonDocument destinationOrganization, CancellationToken cancellationToken = default)
        {
            Validate(manifest);
            return Task.FromResult(DateDrivenReplication.Plan(manifest.CollectionName,
                manifest.Enabled ? Scoped(source, sourceOrganizationId, manifest.RecordIds) : Array.Empty<BsonDocument>(),
                Scoped(destination, destinationOrganization["Id"].AsString, manifest.RecordIds)));
        }

        public static Task<ApplicationDataReplicationResult> ApplyScopedSnapshotAsync(ApplicationDataReplicationManifest manifest,
            IReadOnlyList<BsonDocument> source, string sourceOrganizationId, IReadOnlyList<BsonDocument> destination,
            BsonDocument destinationOrganization, IMongoDatabase database, CancellationToken ct)
        {
            Validate(manifest);
            if (!manifest.Enabled) return Task.FromResult(new ApplicationDataReplicationResult());
            return DateDrivenReplication.ApplyAsync(manifest.CollectionName, database.GetCollection<BsonDocument>(manifest.CollectionName),
                Scope(destinationOrganization["Id"].AsString, manifest.RecordIds),
                Scoped(source, sourceOrganizationId, manifest.RecordIds), destinationOrganization, null, ct);
        }

        // Retained for existing storage-level callers of the snapshot primitive. The supplied
        // source is already selected; only record identity determines insert versus replace.
        internal static async Task<ApplicationDataReplicationResult> ApplySnapshotAsync(
            ApplicationDataReplicationResult result, IReadOnlyList<BsonDocument> source,
            IReadOnlyList<BsonDocument> destination, BsonDocument destinationOrganization,
            ISet<string> excluded, Func<BsonDocument, CancellationToken, Task> insert,
            Func<BsonDocument, BsonDocument, CancellationToken, Task<bool>> replace,
            CancellationToken cancellationToken = default)
        {
            var existing = destination.Select(x => x["_id"]).ToHashSet();
            foreach (var row in source)
            {
                var present = existing.Contains(row["_id"]);
                var id = row["_id"].AsString;
                var copy = DateDrivenReplication.Copy(row, destinationOrganization, null, "Organization");
                try
                {
                if (!result.IsPreview)
                {
                    if (!present) await insert(copy, cancellationToken);
                    else if (!await replace(new BsonDocument("_id", id).Add("Organization.Id", destinationOrganization["Id"]), copy, cancellationToken))
                    { result.Failed[id] = "destination_write_failed"; continue; }
                }
                (present ? result.Updated : result.Created).Add(id);
                }
                catch (MongoException ex) { result.Failed[id] = ex.GetType().Name; }
            }
            return result;
        }

        
    }
}
