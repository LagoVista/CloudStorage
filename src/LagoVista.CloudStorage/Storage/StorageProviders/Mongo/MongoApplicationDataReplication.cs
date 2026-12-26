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
    public sealed class ApplicationDataReplicationManifest
    {
        public string CollectionName { get; set; }
        public bool Enabled { get; set; }
        public string[] RecordIds { get; set; } = Array.Empty<string>();
        public string[] ExcludedFields { get; set; } = Array.Empty<string>();
    }

    public sealed class ApplicationDataReplicationResult
    {
        public string CollectionName { get; internal set; }
        public List<string> Created { get; } = new List<string>();
        public List<string> Updated { get; } = new List<string>();
        public List<string> Unchanged { get; } = new List<string>();
        public List<string> DestinationOnly { get; } = new List<string>();
        public Dictionary<string, string> Failed { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
    }

    /// <summary>One-way ApplicationData proof. The caller supplies trusted org identities and separate databases.
    /// This is a storage primitive, not an endpoint, scheduler or environment credential provider.</summary>
    public sealed class MongoApplicationDataReplication
    {
        private const string Version = "_storageVersion";
        private const string Expiration = "_storageExpiresUtc";
        private const string OrganizationPath = "Organization.Id";
        private readonly IMongoDatabase _source;
        private readonly IMongoDatabase _destination;
        private readonly string _sourceOrganizationId;
        private readonly BsonDocument _destinationOrganization;
        private readonly string _destinationOrganizationId;

        public MongoApplicationDataReplication(IMongoDatabase source, IMongoDatabase destination,
            string sourceOrganizationId, BsonDocument destinationOrganization)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _destination = destination ?? throw new ArgumentNullException(nameof(destination));
            if (String.IsNullOrWhiteSpace(sourceOrganizationId))
                throw new ArgumentException("Source organization is required.", nameof(sourceOrganizationId));
            if (destinationOrganization == null || !destinationOrganization.TryGetValue("Id", out var id)
                || !id.IsString || String.IsNullOrWhiteSpace(id.AsString))
                throw new ArgumentException("Destination organization is required.", nameof(destinationOrganization));
            if (ReferenceEquals(source.Client, destination.Client) && source.DatabaseNamespace.Equals(destination.DatabaseNamespace))
                throw new ArgumentException("Replication requires separate source and destination databases.");
            _sourceOrganizationId = sourceOrganizationId;
            _destinationOrganization = (BsonDocument)destinationOrganization.DeepClone();
            _destinationOrganizationId = id.AsString;
        }

        public async Task<ApplicationDataReplicationResult> ReplicateAsync(ApplicationDataReplicationManifest manifest,
            CancellationToken cancellationToken = default)
        {
            if (manifest == null) throw new ArgumentNullException(nameof(manifest));
            var result = new ApplicationDataReplicationResult { CollectionName = manifest.CollectionName };
            if (!manifest.Enabled) return result;
            if (String.IsNullOrWhiteSpace(manifest.CollectionName))
                throw new ArgumentException("Collection name is required.", nameof(manifest));

            var recordIds = manifest.RecordIds ?? Array.Empty<string>();
            var excluded = new HashSet<string>(manifest.ExcludedFields ?? Array.Empty<string>(), StringComparer.Ordinal);
            excluded.Remove(Version);
            excluded.Remove(Expiration);
            if (excluded.Any(field => String.IsNullOrWhiteSpace(field) || field.Contains(".") ||
                field.StartsWith("$", StringComparison.Ordinal) || field == "_id" || field == "Organization"))
                throw new ArgumentException("Exclusions must be top-level destination-owned fields, not identity or organization.", nameof(manifest));

            var sourceCollection = _source.GetCollection<BsonDocument>(manifest.CollectionName);
            var destinationCollection = _destination.GetCollection<BsonDocument>(manifest.CollectionName);
            var sourceScope = Scope(_sourceOrganizationId, recordIds);
            var destinationScope = Scope(_destinationOrganizationId, recordIds);

            // Only approved source fields enter the replication payload.
            var projection = new BsonDocument(Version, 0).Add(Expiration, 0);
            foreach (var field in excluded)
                projection[field] = 0;

            var source = await sourceCollection.Find(sourceScope).Project<BsonDocument>(projection)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            var destination = await destinationCollection.Find(destinationScope)
                .ToListAsync(cancellationToken).ConfigureAwait(false);

            return await ApplySnapshotAsync(result, source, destination, _destinationOrganization, excluded,
                (document, token) => destinationCollection.InsertOneAsync(document, cancellationToken: token),
                async (filter, document, token) => (await destinationCollection.ReplaceOneAsync(filter, document,
                    cancellationToken: token).ConfigureAwait(false)).MatchedCount == 1,
                cancellationToken).ConfigureAwait(false);
        }

        // Keep snapshot comparison deterministic; the caller supplies Mongo's conditional writes.
        internal static async Task<ApplicationDataReplicationResult> ApplySnapshotAsync(
            ApplicationDataReplicationResult result, IReadOnlyList<BsonDocument> source,
            IReadOnlyList<BsonDocument> destination, BsonDocument destinationOrganization,
            ISet<string> excluded, Func<BsonDocument, CancellationToken, Task> insert,
            Func<BsonDocument, BsonDocument, CancellationToken, Task<bool>> replace,
            CancellationToken cancellationToken = default)
        {
            var byId = destination.ToDictionary(record => record["_id"], record => record);
            var sourceIds = new HashSet<BsonValue>(source.Select(record => record["_id"]));

            foreach (var record in destination)
                if (!sourceIds.Contains(record["_id"]))
                    result.DestinationOnly.Add(record["_id"].ToString());

            foreach (var record in source)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = record["_id"];
                var key = id.ToString();
                try
                {
                    byId.TryGetValue(id, out var current);
                    var desired = (BsonDocument)record.DeepClone();
                    desired["Organization"] = destinationOrganization.DeepClone();
                    desired.Remove(Version);
                    desired.Remove(Expiration);
                    foreach (var field in excluded)
                        desired.Remove(field);
                    // Never import provider tokens or destination-local values. Preserve local fields on update.
                    if (current != null)
                    {
                        foreach (var field in excluded.Concat(new[] { Expiration }))
                            if (current.TryGetValue(field, out var local))
                                desired[field] = local.DeepClone();

                        var comparison = (BsonDocument)current.DeepClone();
                        comparison.Remove(Version);
                        if (Canonicalize(desired).Equals(Canonicalize(comparison)))
                        {
                            result.Unchanged.Add(key);
                            continue;
                        }
                    }

                    desired[Version] = Guid.NewGuid().ToString("N");
                    if (current == null)
                    {
                        // Insert, never upsert: an existing ID outside the destination org must not be overwritten.
                        await insert(desired, cancellationToken).ConfigureAwait(false);
                        result.Created.Add(key);
                    }
                    else
                    {
                        var filter = new BsonDocument("_id", id).Add(OrganizationPath, destinationOrganization["Id"]);
                        filter[Version] = current.TryGetValue(Version, out var version)
                            ? version : new BsonDocument("$exists", false);
                        if (await replace(filter, desired, cancellationToken).ConfigureAwait(false))
                            result.Updated.Add(key);
                        else
                            result.Failed[key] = "destination_changed_during_replication";
                    }
                }
                catch (MongoWriteException ex)
                {
                    result.Failed[key] = $"mongo_write_{ex.WriteError?.Code}";
                }
                catch (MongoException ex)
                {
                    result.Failed[key] = ex.GetType().Name;
                }
            }
            return result;
        }

        internal static BsonDocument Scope(string organizationId, string[] recordIds)
        {
            var filter = new BsonDocument(OrganizationPath, organizationId);
            if (recordIds.Length > 0)
                filter["_id"] = new BsonDocument("$in", new BsonArray(recordIds));
            return filter;
        }

        internal static BsonValue Canonicalize(BsonValue value)
        {
            if (value.IsBsonDocument)
                return new BsonDocument(value.AsBsonDocument.Elements.OrderBy(element => element.Name, StringComparer.Ordinal)
                    .Select(element => new BsonElement(element.Name, Canonicalize(element.Value))));
            if (value.IsBsonArray)
                return new BsonArray(value.AsBsonArray.Select(Canonicalize));
            return value;
        }
    }
}
