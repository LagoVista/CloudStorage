using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MongoDB.Bson;
using System;

namespace LagoVista.StorageProvider.Tests.Mongo
{
    [TestClass]
    public sealed class ProducedArtifactSampleSelectionTests
    {
        private static BsonDocument Row(string kind) => new BsonDocument("_id", "sample-id")
            .Add("Organization", new BsonDocument("Id", "dev-org"))
            .Add("OwnerOrganizationId", "dev-org")
            .Add("SampleKind", new BsonDocument("Id", kind))
            .Add("CurrentContentVersion", 3)
            .Add("LastUpdatedDate", "2026-12-01T00:00:00.000Z");

        [TestMethod]
        public void SelectsEveryAuthoredSampleKindAndExcludesExecutionRecords()
        {
            foreach (var kind in new[] { "canonical", "testinput", "edgecase", "negativeexample" })
                Assert.IsTrue(ProducedArtifactSampleSelection.IsSample(Row(kind)));
            Assert.IsFalse(ProducedArtifactSampleSelection.IsSample(Row("notapplicable")));
            Assert.IsFalse(ProducedArtifactSampleSelection.IsSample(new BsonDocument()));
        }

        [TestMethod]
        public void ScopeIsOrganizationKindAndOptionalIdsWithDateWindow()
        {
            var scope = ProducedArtifactSampleSelection.Scope("dev-org", new[] { "sample-id" });
            Assert.AreEqual("dev-org", scope["Organization.Id"].AsString);
            Assert.AreEqual("sample-id", scope["_id"]["$in"][0].AsString);
            Assert.AreEqual(4, scope["SampleKind.Id"]["$in"].AsBsonArray.Count);
            var changes = ProducedArtifactSampleSelection.Changes("dev-org",
                DateDrivenReplication.Epoch, DateDrivenReplication.Epoch.AddDays(1), new[] { "sample-id" });
            Assert.AreEqual(scope, changes["$and"][0].AsBsonDocument);
            Assert.AreEqual(4, changes["$and"][1]["$or"].AsBsonArray.Count);
        }

        [TestMethod]
        public void LegacyOwnerMapsWithoutMutatingSourceOrOtherFields()
        {
            var source = Row("canonical");
            var legacy = ProducedArtifactSampleSelection.MapLegacyOwner(source, "live-org");
            var copy = DateDrivenReplication.Copy(legacy, new BsonDocument("Id", "live-org"), null);
            Assert.AreEqual("dev-org", source["OwnerOrganizationId"].AsString);
            Assert.AreEqual("live-org", copy["OwnerOrganizationId"].AsString);
            Assert.AreEqual("live-org", copy["Organization"]["Id"].AsString);
            Assert.AreEqual(source["CurrentContentVersion"], copy["CurrentContentVersion"]);
            Assert.AreEqual(source["LastUpdatedDate"], copy["LastUpdatedDate"]);
            Assert.AreEqual(source["SampleKind"], copy["SampleKind"]);
        }
    }
}
