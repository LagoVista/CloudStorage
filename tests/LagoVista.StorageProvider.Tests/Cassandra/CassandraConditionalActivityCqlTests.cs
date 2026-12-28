using LagoVista.CloudStorage.Storage;
using LagoVista.CloudStorage.Storage.StorageProviders.Cassandra;
using LagoVista.Core.Interfaces;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;

namespace LagoVista.StorageProvider.Tests.Cassandra
{
    [TestClass]
    public class CassandraConditionalActivityCqlTests
    {
        [TestMethod]
        public void ConditionalInsertIsOptInAndRetainsExistingTtlSyntax()
        {
            var definition = new StorageDefinition<TestRecord>().KeyBy(item => item.Id)
                .TimeBy(item => item.CreationDate).PartitionBy(item => item.OrganizationId);
            var map = new CassandraRecordMap<TestRecord>(new ActivityRecordStoreOptions<TestRecord>(definition));
            var ordinary = map.InsertCql();
            Assert.AreEqual(ordinary + " USING TTL ?", map.InsertCql(true));
            Assert.AreEqual(ordinary + " IF NOT EXISTS", map.InsertCql(false, true));
            Assert.AreEqual(ordinary + " IF NOT EXISTS USING TTL ?", map.InsertCql(true, true));
        }

        [TestMethod]
        public void LifetimeCapCanOnlyShortenExistingExpiringRetention()
        {
            var definition = new StorageDefinition<TestRecord>().KeyBy(item => item.Id)
                .TimeBy(item => item.CreationDate).PartitionBy(item => item.OrganizationId)
                .RetainFor(TimeSpan.FromSeconds(60));
            var map = new CassandraRecordMap<TestRecord>(new ActivityRecordStoreOptions<TestRecord>(definition));
            Assert.AreEqual(20, map.ResolveConditionalRetentionSeconds("org", TimeSpan.FromSeconds(20)).Value);
            Assert.AreEqual(60, map.ResolveConditionalRetentionSeconds("org", TimeSpan.FromSeconds(120)).Value);
            var policy = new StorageRetentionPolicy().AddDefault(StorageRecordClass.ActivityRecord, TimeSpan.FromSeconds(60))
                .AddOverride(StorageRecordClass.ActivityRecord, "hold", isProtected: true);
            definition.UseRetentionPolicy(StorageRecordClass.ActivityRecord, policy);
            Assert.ThrowsExactly<InvalidOperationException>(() => map.ResolveConditionalRetentionSeconds("hold", TimeSpan.FromSeconds(20)));
            Assert.IsNull(map.ResolveConditionalRetentionSeconds("hold", null));
        }

        public sealed class TestRecord : IActivityRecord
        {
            public string Id { get; set; }
            public string OrganizationId { get; set; }
            public string Organization { get; set; }
            public DateTime CreationDate { get; set; }
        }
    }
}
