using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MongoDB.Bson;
using MongoDB.Driver;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.StorageProvider.Tests.Mongo
{
    [TestClass]
    public sealed class ApplicationDataReplicationSnapshotTests
    {
        private const string SourceOrg = "source-org";
        private const string DestinationOrg = "destination-org";
        private const string ModelId = "F2BBAF75B9628123DDC3FD5CCBEC99BC";
        private const string GlossaryId = "5EC09782CB67206CA80CE2225FBCF7C4";

        [TestMethod]
        public async Task SnapshotCreatesUpdatesRetriesAndReportsDestinationOnlyWithoutDeleting()
        {
            var embedding = Record(ModelId, SourceOrg);
            embedding["Definition"] = new BsonDocument { { "Key", "openai-text-embedding-3-large" },
                { "Revision", 1 }, { "Cost", new BsonDecimal128(Decimal128.Parse("0.13")) } };
            embedding["LocalSettings"] = "excluded";
            embedding["_storageExpiresUtc"] = new BsonDateTime(DateTime.UtcNow);
            var retry = Record("retry", SourceOrg);
            var source = new[] { embedding, retry };
            var destination = new Dictionary<string, BsonDocument>
            {
                ["destination-only"] = Record("destination-only", DestinationOrg)
            };
            var exclusions = new HashSet<string> { "LocalSettings" };
            var failRetry = true;
            Task Insert(BsonDocument document, CancellationToken token)
            {
                var id = document["_id"].AsString;
                if (id == "retry" && failRetry)
                    throw new MongoException("simulated insert failure");
                destination.Add(id, (BsonDocument)document.DeepClone());
                return Task.CompletedTask;
            }

            Task<bool> Replace(BsonDocument filter, BsonDocument document, CancellationToken token)
            {
                var id = filter["_id"].AsString;
                Assert.AreEqual(DestinationOrg, filter["Organization.Id"].AsString);
                Assert.AreEqual(destination[id]["_storageVersion"], filter["_storageVersion"]);
                destination[id] = (BsonDocument)document.DeepClone();
                return Task.FromResult(true);
            }

            Task<ApplicationDataReplicationResult> Run() => MongoApplicationDataReplication.ApplySnapshotAsync(
                new ApplicationDataReplicationResult { CollectionName = "RegistryModelRecord" },
                source, destination.Values.ToArray(), Organization(DestinationOrg), exclusions, Insert, Replace);

            var first = await Run();
            CollectionAssert.AreEqual(new[] { ModelId }, first.Created);
            CollectionAssert.AreEqual(new[] { "destination-only" }, first.DestinationOnly);
            Assert.IsTrue(first.Failed.ContainsKey("retry"));
            var copied = destination[ModelId];
            Assert.AreEqual(embedding["Definition"], copied["Definition"]);
            Assert.AreEqual(DestinationOrg, copied["Organization"]["Id"].AsString);
            Assert.IsFalse(copied.Contains("LocalSettings"));
            Assert.IsFalse(copied.Contains("_storageExpiresUtc"));
            Assert.AreNotEqual(embedding["_storageVersion"], copied["_storageVersion"]);
            var version = copied["_storageVersion"];

            failRetry = false;
            var retried = await Run();
            CollectionAssert.AreEqual(new[] { "retry" }, retried.Created);
            CollectionAssert.AreEqual(new[] { ModelId }, retried.Unchanged);
            Assert.AreEqual(version, destination[ModelId]["_storageVersion"]);
            Assert.AreEqual(0, retried.Failed.Count);

            destination[ModelId]["LocalSettings"] = "destination-owned";
            embedding["Definition"]["Revision"] = 2;
            var updated = await Run();
            CollectionAssert.AreEqual(new[] { ModelId }, updated.Updated);
            Assert.AreEqual(2, destination[ModelId]["Definition"]["Revision"].AsInt32);
            Assert.AreEqual("destination-owned", destination[ModelId]["LocalSettings"].AsString);
            Assert.AreNotEqual(version, destination[ModelId]["_storageVersion"]);
            var unchanged = await Run();
            Assert.AreEqual(2, unchanged.Unchanged.Count);
            Assert.AreEqual(0, unchanged.Created.Count + unchanged.Updated.Count + unchanged.Failed.Count);
            Assert.IsTrue(destination.ContainsKey("destination-only"));
            Assert.AreEqual(SourceOrg, embedding["Organization"]["Id"].AsString);
            Assert.AreEqual("excluded", embedding["LocalSettings"].AsString);
        }

        [TestMethod]
        public async Task SameSnapshotLogicHandlesGlossaryAndReportsConcurrentDestinationChange()
        {
            var glossary = Record(GlossaryId, SourceOrg);
            glossary["Term"] = "Department";
            var previous = Record(GlossaryId, DestinationOrg);
            previous["Term"] = "Old term";
            var scope = MongoApplicationDataReplication.Scope(SourceOrg, new[] { GlossaryId });
            Assert.AreEqual(SourceOrg, scope["Organization.Id"].AsString);
            Assert.AreEqual(GlossaryId, scope["_id"]["$in"][0].AsString);
            var result = await MongoApplicationDataReplication.ApplySnapshotAsync(
                new ApplicationDataReplicationResult { CollectionName = "InstitutionalGlossaryTerm" },
                new[] { glossary }, new[] { previous }, Organization(DestinationOrg), new HashSet<string>(),
                (document, token) => throw new InvalidOperationException("No insert expected."),
                (filter, document, token) =>
                {
                    Assert.AreEqual(GlossaryId, document["_id"].AsString);
                    Assert.AreEqual("Department", document["Term"].AsString);
                    Assert.AreEqual(previous["_storageVersion"], filter["_storageVersion"]);
                    return Task.FromResult(false);
                });
            Assert.AreEqual("destination_changed_during_replication", result.Failed[GlossaryId]);
            Assert.AreEqual("Old term", previous["Term"].AsString);
            Assert.AreEqual(0, result.Created.Count + result.Updated.Count + result.Unchanged.Count);
        }

        [TestMethod]
        public async Task PreviewUsesManifestScopeAndNeverMutatesSnapshots()
        {
            var changed = Record(ModelId, SourceOrg);
            changed["Definition"] = new BsonDocument("Revision", 2);
            var old = Record(ModelId, DestinationOrg);
            old["Definition"] = new BsonDocument("Revision", 1);
            var created = Record("new", SourceOrg);
            var unchanged = Record("same", SourceOrg);
            var same = Record("same", DestinationOrg);
            var foreignSource = Record("foreign-source", "unrelated");
            var foreignDestination = Record("foreign-destination", "unrelated");
            var extra = Record("extra", DestinationOrg);
            var source = new[] { changed, created, unchanged, foreignSource };
            var destination = new[] { old, same, extra, foreignDestination };
            var sourceBefore = source.Select(record => record.DeepClone()).ToArray();
            var destinationBefore = destination.Select(record => record.DeepClone()).ToArray();
            var manifest = new ApplicationDataReplicationManifest
            {
                CollectionName = "RegistryModelRecord", Enabled = true,
                RecordIds = new[] { ModelId, "new", "same", "extra", "foreign-source", "foreign-destination" }
            };
            var preview = await MongoApplicationDataReplication.PreviewSnapshotAsync(manifest, source, SourceOrg,
                destination, Organization(DestinationOrg));
            Assert.IsTrue(preview.IsPreview);
            CollectionAssert.AreEqual(new[] { ModelId }, preview.Updated);
            CollectionAssert.AreEqual(new[] { "new" }, preview.Created);
            CollectionAssert.AreEqual(new[] { "same" }, preview.Unchanged);
            CollectionAssert.AreEqual(new[] { "extra" }, preview.DestinationOnly);
            Assert.AreEqual(0, preview.Failed.Count);
            CollectionAssert.AreEqual(sourceBefore, source);
            CollectionAssert.AreEqual(destinationBefore, destination);
            manifest.Enabled = false;
            var disabled = await MongoApplicationDataReplication.PreviewSnapshotAsync(manifest, source, SourceOrg,
                destination, Organization(DestinationOrg));
            Assert.AreEqual(0, disabled.Created.Count + disabled.Updated.Count + disabled.Unchanged.Count + disabled.DestinationOnly.Count);
        }

        private static BsonDocument Organization(string id) => new BsonDocument("Id", id);
        private static BsonDocument Record(string id, string org) => new BsonDocument
        {
            { "_id", id }, { "Organization", Organization(org) },
            { "_storageVersion", "original-version" }
        };
    }
}
