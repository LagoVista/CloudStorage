using MongoDB.Bson;
using MongoDB.Driver;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.CloudStorage.Storage.StorageProviders.Mongo
{
    /// <summary>
    /// Source selection for the dedicated ProducedArtifact sample manifest.
    /// SampleKind and LastUpdatedDate are authoritative; no additional tracking state is required.
    /// </summary>
    public static class ProducedArtifactSampleSelection
    {
        public const string Collection = "ProducedArtifact";
        public const string ScopeName = "sample-application-data:" + Collection;
        public const string IndexName = "replication_sample_delta";
        private static readonly string[] SampleKinds = { "canonical", "testinput", "edgecase", "negativeexample" };

        public static bool IsSample(BsonDocument row)
        {
            var kind = row.GetValue("SampleKind", BsonNull.Value);
            if (!kind.IsBsonDocument) return false;
            var id = kind.AsBsonDocument.GetValue("Id", BsonNull.Value);
            return id.IsString && Array.IndexOf(SampleKinds, id.AsString) >= 0;
        }

        public static BsonDocument Scope(string organizationId, string[] recordIds = null)
        {
            return MongoApplicationDataReplication.Scope(organizationId, recordIds)
                .Add("SampleKind.Id", new BsonDocument("$in", new BsonArray(SampleKinds)));
        }

        public static BsonDocument Changes(string organizationId, DateTimeOffset since, DateTimeOffset until,
            string[] recordIds = null) =>
            DateDrivenReplication.And(Scope(organizationId, recordIds), DateDrivenReplication.Window(since, until));

        // Called by an explicit setup action, not discovery, preview or everyday delta reads.
        // Mongo maintains this index on every ordinary artifact insert/update, including a kind change.
        public static Task EnsureIndexAsync(IMongoCollection<BsonDocument> collection, CancellationToken ct = default) =>
            collection.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("Organization.Id")
                    .Ascending("SampleKind.Id").Ascending("LastUpdatedDate"),
                new CreateIndexOptions { Name = IndexName }), cancellationToken: ct);

        public static BsonDocument MapLegacyOwner(BsonDocument source, string destinationOrganizationId)
        {
            var copy = (BsonDocument)source.DeepClone();
            // ProducedArtifact still carries this legacy scalar alongside Organization.
            if (copy.Contains("OwnerOrganizationId"))
                copy["OwnerOrganizationId"] = destinationOrganizationId;
            return copy;
        }
    }
}
