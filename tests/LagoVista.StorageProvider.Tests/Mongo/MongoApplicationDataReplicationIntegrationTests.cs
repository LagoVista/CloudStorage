using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MongoDB.Bson;
using MongoDB.Driver;
using System;
using System.Threading.Tasks;

namespace LagoVista.StorageProvider.Tests.Mongo
{
    [TestClass]
    [TestCategory("Integration")]
    [TestCategory("Mongo")]
    [TestCategory("ApplicationData")]
    [DoNotParallelize]
    public sealed class MongoApplicationDataReplicationIntegrationTests
    {
        private const string SourceOrg = "C8AD4589F26842E7A1AEFBAEFC979C9B";
        private const string DestinationOrg = "11111111111111111111111111111111";
        private const string OtherOrg = "22222222222222222222222222222222";
        private const string ModelId = "F2BBAF75B9628123DDC3FD5CCBEC99BC";
        private const string GlossaryId = "5EC09782CB67206CA80CE2225FBCF7C4";
        private MongoClient _client;
        private IMongoDatabase _source;
        private IMongoDatabase _destination;
        private MongoApplicationDataReplication _replication;

        [TestInitialize]
        public void Setup()
        {
            // Same isolated Mongo test service as existing ApplicationData integration tests.
            _client = new MongoClient("mongodb://nuviot-test:nuviot-test-password@localhost:27018/?authSource=admin&serverSelectionTimeoutMS=5000");
            var suffix = Guid.NewGuid().ToString("N");
            _source = _client.GetDatabase("replication_source_" + suffix);
            _destination = _client.GetDatabase("replication_destination_" + suffix);
            _replication = new MongoApplicationDataReplication(_source, _destination, SourceOrg, Organization(DestinationOrg));
        }

        [TestCleanup]
        public async Task Cleanup()
        {
            if (_source != null) await _client.DropDatabaseAsync(_source.DatabaseNamespace.DatabaseName);
            if (_destination != null) await _client.DropDatabaseAsync(_destination.DatabaseNamespace.DatabaseName);
        }

        [TestMethod]
        public async Task RegistryEmbeddingModel_ReplicatesAndRetriesWithoutTouchingUnrelatedRecords()
        {
            var source = _source.GetCollection<BsonDocument>("RegistryModelRecord");
            var destination = _destination.GetCollection<BsonDocument>("RegistryModelRecord");
            var model = Record(ModelId, SourceOrg);
            // Projected DEV embedding registry shape; no feature assembly or production connection.
            model["Definition"] = new BsonDocument
            {
                { "Key", "openai-text-embedding-3-large" },
                { "Name", "Text Embedding 3 Large" },
                { "Provider", "openai" },
                { "ApiModel", "text-embedding-3-large" },
                { "Active", true },
                { "Revision", 1 },
                { "Meters", new BsonArray { new BsonDocument
                    { { "Meter", 4 }, { "UnitCost", new BsonDecimal128(Decimal128.Parse("0.13")) },
                      { "UnitScale", 1000000 }, { "Currency", "USD" } } } }
            };
            model["LocalSettings"] = "must not export";
            model["_storageExpiresUtc"] = new BsonDateTime(DateTime.UtcNow.AddDays(2));
            const string retryId = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
            const string extraId = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC";
            const string foreignId = "DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD";
            await source.InsertManyAsync(new[] { model, Record(retryId, SourceOrg), Record(foreignId, OtherOrg) });
            await destination.InsertManyAsync(new[] { Record(retryId, OtherOrg), Record(extraId, DestinationOrg) });

            var manifest = new ApplicationDataReplicationManifest
            {
                Enabled = true, CollectionName = "RegistryModelRecord", ExcludedFields = new[] { "LocalSettings" }
            };
            var first = await _replication.ReplicateAsync(manifest);
            CollectionAssert.AreEqual(new[] { ModelId }, first.Created);
            Assert.AreEqual(0, first.DestinationOnly.Count);
            Assert.AreEqual(1, first.Failed.Count);
            Assert.IsTrue(first.Failed.ContainsKey(retryId));
            Assert.IsNull(manifest.LastSyncDate); // failed batch must retain the watermark
            Assert.AreEqual(OtherOrg, (await Read(destination, retryId))["Organization"]["Id"].AsString);
            Assert.IsNull(await Read(destination, foreignId));
            var copied = await Read(destination, ModelId);
            Assert.AreEqual(DestinationOrg, copied["Organization"]["Id"].AsString);
            Assert.AreEqual(model["Definition"], copied["Definition"]);
            Assert.AreEqual(model["CreationDate"], copied["CreationDate"]);
            Assert.AreEqual(model["LocalSettings"],copied["LocalSettings"]);
            Assert.AreEqual(model["_storageExpiresUtc"],copied["_storageExpiresUtc"]);
            Assert.AreEqual(model["_storageVersion"], copied["_storageVersion"]);
            var firstVersion = copied["_storageVersion"];

            // Resolve the deliberately injected test-only ID collision and rerun.
            await destination.DeleteOneAsync(new BsonDocument("_id", retryId));
            var retry = await _replication.ReplicateAsync(manifest);
            CollectionAssert.AreEqual(new[] { retryId }, retry.Created);
            CollectionAssert.AreEqual(new[] { ModelId }, retry.Updated);
            Assert.AreEqual(0, retry.Failed.Count);
            Assert.IsNotNull(manifest.LastSyncDate); // successful batch records captured source date
            Assert.AreEqual(firstVersion, (await Read(destination, ModelId))["_storageVersion"]);

            await destination.UpdateOneAsync(new BsonDocument("_id", ModelId),
                Builders<BsonDocument>.Update.Set("LocalSettings", "destination owned"));
            await source.UpdateOneAsync(new BsonDocument("_id", ModelId),
                Builders<BsonDocument>.Update.Set("Definition.Revision", 2).Set("LastUpdatedDate", "2026-12-26T20:00:00.000Z"));
            await source.UpdateOneAsync(new BsonDocument("_id", ModelId), Builders<BsonDocument>.Update.Set("LastUpdatedDate", DateDrivenReplication.CaptureSourceTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ")));
            await Task.Delay(5);
            var update = await _replication.ReplicateAsync(manifest);
            CollectionAssert.AreEqual(new[] { ModelId }, update.Updated);
            var updated = await Read(destination, ModelId);
            Assert.AreEqual(2, updated["Definition"]["Revision"].AsInt32);
            Assert.AreEqual("must not export", updated["LocalSettings"].AsString);
            Assert.AreEqual(firstVersion, updated["_storageVersion"]);
            Assert.AreEqual((await Read(source, ModelId))["LastUpdatedDate"],updated["LastUpdatedDate"]);

            var repeat = await _replication.ReplicateAsync(manifest);
            Assert.AreEqual(0, repeat.Unchanged.Count);
            Assert.AreEqual(0, repeat.Created.Count + repeat.Updated.Count + repeat.Failed.Count);
            Assert.AreEqual(0,repeat.DestinationOnly.Count);
            Assert.IsNotNull(await Read(destination, extraId));
            Assert.AreEqual(SourceOrg, (await Read(source, ModelId))["Organization"]["Id"].AsString);
            Assert.AreEqual("must not export", (await Read(source, ModelId))["LocalSettings"].AsString);
        }

        [TestMethod]
        public async Task GlossaryReplicatesByManifestAlone_WithOptInAndRecordScope()
        {
            var source = _source.GetCollection<BsonDocument>("InstitutionalGlossaryTerm");
            var destination = _destination.GetCollection<BsonDocument>("InstitutionalGlossaryTerm");
            var term = Record(GlossaryId, SourceOrg);
            term["Key"] = "department";
            term["Term"] = "Department";
            const string outsideId = "EEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEE";
            await source.InsertManyAsync(new[] { term, Record(outsideId, SourceOrg) });
            var manifest = new ApplicationDataReplicationManifest
            {
                CollectionName = "InstitutionalGlossaryTerm", RecordIds = new[] { GlossaryId }
            };
            var disabled = await _replication.ReplicateAsync(manifest);
            Assert.AreEqual(0, disabled.Created.Count);
            Assert.IsNull(await Read(destination, GlossaryId));
            manifest.Enabled = true;
            var run = await _replication.ReplicateAsync(manifest);
            CollectionAssert.AreEqual(new[] { GlossaryId }, run.Created);
            Assert.AreEqual("Department", (await Read(destination, GlossaryId))["Term"].AsString);
            Assert.IsNull(await Read(destination, outsideId));
            var repeat = await _replication.ReplicateAsync(manifest);
            Assert.AreEqual(0,repeat.Created.Count+repeat.Updated.Count);
        }

        [TestMethod]
        public async Task NativeDateWindowIncludesLowerBoundaryExcludesUpperAndTreatsMissingAsEpoch()
        {
            var docs = _source.GetCollection<BsonDocument>("date_window");
            var lower = DateTimeOffset.Parse("2026-12-01T00:00:00.000Z");
            var upper = lower.AddSeconds(1);
            await docs.InsertManyAsync(new[] {
                new BsonDocument("_id","missing"),
                new BsonDocument("_id","older").Add("LastUpdatedDate",lower.AddMilliseconds(-1).ToString("yyyy-MM-ddTHH:mm:ss.fffZ")),
                new BsonDocument("_id","at-lower").Add("LastUpdatedDate",lower.ToString("yyyy-MM-ddTHH:mm:ss.fffZ")),
                new BsonDocument("_id","native").Add("LastUpdatedDate",new BsonDateTime(lower.UtcDateTime)),
                new BsonDocument("_id","at-upper").Add("LastUpdatedDate",upper.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"))
            });
            var changes = await docs.Find(DateDrivenReplication.Window(lower,upper)).ToListAsync();
            CollectionAssert.AreEquivalent(new[]{"at-lower","native"},System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Select(changes,x=>x["_id"].AsString)));
            var initial = await docs.Find(DateDrivenReplication.Window(DateDrivenReplication.Epoch,upper)).ToListAsync();
            Assert.AreEqual(4,initial.Count);
            Assert.IsTrue(initial.Exists(x=>x["_id"]=="missing"));
        }

        private static BsonDocument Organization(string id) => new BsonDocument
        {
            { "Id", id }, { "Text", "Software Logistics" }, { "Indexer", "eh" }
        };

        private static BsonDocument Record(string id, string organization) => new BsonDocument
        {
            { "_id", id }, { "Organization", Organization(organization) },
            { "CreationDate", "2026-12-23T13:57:21.254Z" }, { "LastUpdatedDate", "2026-12-23T13:57:21.254Z" },
            { "_storageVersion", "source-token" }
        };

        private static Task<BsonDocument> Read(IMongoCollection<BsonDocument> collection, string id) =>
            collection.Find(new BsonDocument("_id", id)).FirstOrDefaultAsync();
    }

}
