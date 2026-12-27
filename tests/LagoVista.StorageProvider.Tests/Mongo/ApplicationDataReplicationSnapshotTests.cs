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
        public void DateWindowUsesNativeDatesAndCanonicalStringsAndMissingMeansEpoch()
        {
            var epoch = DateDrivenReplication.Epoch;
            var until = epoch.AddDays(1);
            Assert.AreEqual(epoch, DateDrivenReplication.Timestamp(new BsonDocument()));
            Assert.AreEqual(epoch, DateDrivenReplication.Timestamp(new BsonDocument("LastUpdatedDate", BsonNull.Value)));
            Assert.AreEqual(until, DateDrivenReplication.Timestamp(new BsonDocument("LastUpdatedDate", new BsonDateTime(until.UtcDateTime))));
            Assert.AreEqual(until, DateDrivenReplication.Timestamp(new BsonDocument("LastUpdatedDate", "1970-01-02T00:00:00.000Z")));
            Assert.AreEqual(4, DateDrivenReplication.Window(epoch,until)["$or"].AsBsonArray.Count);
            Assert.AreEqual(2, DateDrivenReplication.Window(epoch.AddSeconds(1),until)["$or"].AsBsonArray.Count);
            Assert.ThrowsException<FormatException>(() => DateDrivenReplication.Timestamp(new BsonDocument("LastUpdatedDate","invalid")));
        }

        [TestMethod]
        public void CopyRetainsAllFieldsExceptDestinationOwnershipAndAuditUsers()
        {
            var row = new BsonDocument("_id",ModelId).Add("Organization",new BsonDocument("Id",SourceOrg))
                .Add("CreatedBy",new BsonDocument("Id","old-user")).Add("LastUpdatedBy",new BsonDocument("Id","old-user"))
                .Add("CreationDate","2026-01-01T00:00:00Z").Add("LastUpdatedDate","2026-12-01T00:00:00Z")
                .Add("ETag","source-tag").Add("_storageVersion","source-version").Add("_storageExpiresUtc",new BsonDateTime(DateTime.UtcNow))
                .Add("IsPublic",true).Add("LocalSettings","source-owned").Add("Payload",new BsonDocument("x",1));
            var expected = (BsonDocument)row.DeepClone();
            var owner = new BsonDocument("Id",DestinationOrg);
            var actor = new BsonDocument("Id","new-user");
            expected["Organization"]=owner; expected["CreatedBy"]=actor; expected["LastUpdatedBy"]=actor;
            Assert.AreEqual(expected,DateDrivenReplication.Copy(row,owner,actor));
            Assert.AreEqual(SourceOrg,row["Organization"]["Id"].AsString);
        }

        [TestMethod]
        public async Task SelectedRecordsUpdateByIdentityRegardlessOfPayloadAndScope()
        {
            BsonDocument Row(string id,string owner) => new BsonDocument("_id",id).Add("Organization",new BsonDocument("Id",owner));
            var manifest=new ApplicationDataReplicationManifest { CollectionName="RegistryModelRecord",Enabled=true,RecordIds=new[]{"same","new"} };
            var source=new[]{Row("same",SourceOrg),Row("new",SourceOrg),Row("outside",SourceOrg)};
            var dest=new[]{Row("same",DestinationOrg),Row("destination-only",DestinationOrg)};
            var plan=await MongoApplicationDataReplication.PreviewSnapshotAsync(manifest,source,SourceOrg,dest,new BsonDocument("Id",DestinationOrg));
            CollectionAssert.AreEqual(new[]{"same"},plan.Updated);
            CollectionAssert.AreEqual(new[]{"new"},plan.Created);
            Assert.AreEqual(0,plan.Unchanged.Count+plan.DestinationOnly.Count);
        }
    }
}
