using LagoVista.CloudStorage.Storage;
using LagoVista.CloudStorage.Storage.ConnectionSettings;
using LagoVista.CloudStorage.Storage.StorageProviders.Cassandra;
using LagoVista.Core.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace LagoVista.StorageProvider.Tests.Cassandra
{
    [TestClass, TestCategory("Integration"), TestCategory("Cassandra"), TestCategory("CassandraActivityRecord"), DoNotParallelize]
    public class CassandraConditionalActivityRecordStoreIntegrationTests
    {
        [TestMethod]
        public async Task ConcurrentSameKeyKeepsOriginalPayloadAndDoesNotRefreshTtl()
        {
            using var factory = new CassandraSessionFactory(new TestSettings());
            var registrations = new ServiceCollection();
            registrations.AddSingleton<ICassandraSessionFactory>(factory);
            registrations.AddConditionalActivityRecordStore<ConditionalActivityTestRecord>(definition => definition
                .PartitionBy(item => item.OrganizationId).PartitionBy(item => item.AppInstanceId)
                .BucketBy(LagoVista.CloudStorage.Storage.StorageProviders.AzureTable.StoragePeriod.Month)
                .RetainFor(TimeSpan.FromSeconds(60)));
            using var services = registrations.BuildServiceProvider();
            var store = services.GetRequiredService<IConditionalActivityRecordStore<ConditionalActivityTestRecord>>();
            var created = DateTime.UtcNow;
            var first = new ConditionalActivityTestRecord
            {
                Id = Guid.NewGuid().ToString("N"), OrganizationId = Guid.NewGuid().ToString("N"),
                AppInstanceId = Guid.NewGuid().ToString("N"), CreationDate = created, Message = "first"
            };
            var competing = new ConditionalActivityTestRecord
            {
                Id = first.Id, OrganizationId = first.OrganizationId, AppInstanceId = first.AppInstanceId,
                CreationDate = created, Message = "competing"
            };
            var results = await Task.WhenAll(store.TryInsertAsync(first, maximumLifetime: TimeSpan.FromSeconds(20)), store.TryInsertAsync(competing, maximumLifetime: TimeSpan.FromSeconds(20)));
            Assert.AreEqual(1, results.Count(item => item.Applied));
            var accepted = results.Single(item => item.Applied).Current;
            Assert.AreEqual(accepted.Message, results.Single(item => !item.Applied).Current.Message);

            var session = await factory.GetSessionAsync();
            var statement = await session.PrepareAsync("SELECT TTL(message) AS remaining FROM conditional_activity_test_record WHERE organization_id = ? AND app_instance_id = ? AND time_bucket = ? AND creation_date = ? AND id = ?");
            async Task<int> ReadTtl() => (await session.ExecuteAsync(statement.Bind(first.OrganizationId, first.AppInstanceId,
                created.ToString("yyyy-MM"), new DateTimeOffset(created), first.Id))).Single().GetValue<int>("remaining");
            var originalTtl = await ReadTtl();
            Assert.IsTrue(originalTtl <= 20, "Per-write cap must not exceed the event deadline.");
            await Task.Delay(TimeSpan.FromSeconds(2));
            var retry = await store.TryInsertAsync(competing, maximumLifetime: TimeSpan.FromSeconds(20));
            Assert.IsFalse(retry.Applied);
            Assert.AreEqual(accepted.Message, retry.Current.Message);
            Assert.IsTrue(await ReadTtl() < originalTtl, "A failed conditional insert must not refresh TTL.");
            var page = await store.QueryAsync(new HistoryQuery<ConditionalActivityTestRecord>()
                .Between(created.AddMinutes(-1), created.AddMinutes(1))
                .Where(item => item.OrganizationId, StorageFilterOperator.Equal, first.OrganizationId)
                .Where(item => item.AppInstanceId, StorageFilterOperator.Equal, first.AppInstanceId));
            Assert.AreEqual(1, page.Items.Count);
            Assert.AreEqual(accepted.Message, page.Items.Single().Message);
        }

        public sealed class ConditionalActivityTestRecord : IActivityRecord
        {
            public string Id { get; set; }
            public string OrganizationId { get; set; }
            public string Organization { get; set; }
            public string AppInstanceId { get; set; }
            public DateTime CreationDate { get; set; }
            public string Message { get; set; }
        }

        private sealed class TestSettings : ICassandraStorageSettings
        {
            public IReadOnlyList<string> ContactPoints { get; } = new[] { "127.0.0.1" };
            public string UserName => "cassandra";
            public string Password => "cassandra";
            public string Keyspace => "nuviot_storage_tests";
            public int Port => 19042;
            public string LocalDataCenter => "datacenter1";
        }
    }
}
