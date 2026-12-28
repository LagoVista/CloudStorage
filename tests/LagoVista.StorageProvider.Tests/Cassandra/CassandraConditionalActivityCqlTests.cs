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

        public sealed class TestRecord : IActivityRecord
        {
            public string Id { get; set; }
            public string OrganizationId { get; set; }
            public string Organization { get; set; }
            public DateTime CreationDate { get; set; }
        }
    }
}
