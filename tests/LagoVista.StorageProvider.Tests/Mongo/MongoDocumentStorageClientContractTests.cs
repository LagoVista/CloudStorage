using LagoVista.CloudStorage.Storage.ConnectionSettings;
using LagoVista.CloudStorage.Storage.StorageProviders;
using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using LagoVista.StorageProvider.Tests.DocumentStorage;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using LagoVista.Core.Models;
using LagoVista.Core.Models.UIMetaData;
using System.Linq;
using MongoDB.Driver;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace LagoVista.StorageProvider.Tests.Mongo
{
    [TestClass]
    [DoNotParallelize]
    [TestCategory("Mongo")]
    [TestCategory("Integration")]
    [TestCategory("DocumentStorageContract")]
    public class MongoDocumentStorageClientContractTests
    {
        private MongoDocumentStorageConnectionSettings _settings;
        private MongoClient _cleanupClient;
        private MongoDocumentStorageClient _client;

        [TestInitialize]
        public void Setup()
        {
            _settings = new MongoDocumentStorageConnectionSettings
            {
                Hosts = new List<string> { "localhost" }.AsReadOnly(),
                Port = 27018,
                UserName = "nuviot-test",
                Password = "nuviot-test-password",
                AuthenticationDatabase = "admin",
                DatabaseName = $"doc_contract_{Guid.NewGuid():N}"
            };

            var factory = new MongoStorageClientFactory();
            _client = new MongoDocumentStorageClient(_settings, new DocumentCollectionNameResolver(), factory);
            _cleanupClient = new MongoClient(_settings.BuildConnectionString());
        }

        [TestCleanup]
        public async Task Cleanup()
        {
            if (_cleanupClient != null && _settings != null && !String.IsNullOrWhiteSpace(_settings.DatabaseName))
                await _cleanupClient.DropDatabaseAsync(_settings.DatabaseName);
        }

        [TestMethod]
        public Task DatabaseIdentity_MatchesConfiguredDatabase() =>
            DocumentStorageClientContract.DatabaseIdentityAsync(_client, _settings.DatabaseName);

        [TestMethod]
        public Task CrudLifecycle_SatisfiesSharedContract() =>
            DocumentStorageClientContract.CrudLifecycleAsync(_client, "ORG1");

        [TestMethod]
        public Task NotFoundSemantics_SatisfySharedContract() =>
            DocumentStorageClientContract.NotFoundSemanticsAsync(_client, "ORG1");

        [TestMethod]
        public Task QueryAndPaging_SatisfySharedContract() =>
            DocumentStorageClientContract.QueryAndPagingAsync(_client);

        [TestMethod]
        public Task OptimisticConcurrency_SatisfiesSharedContract() =>
            DocumentStorageClientContract.OptimisticConcurrencyAsync(_client);

        [TestMethod]
        public Task Patch_SatisfiesSharedContract() =>
            DocumentStorageClientContract.PatchAsync(_client);

        [TestMethod]
        public Task RuntimeTypedPatch_SatisfiesSharedContract() =>
            DocumentStorageClientContract.RuntimeTypedPatchAsync(_client);

        [TestMethod]
        public Task ProjectionAndKeyLookup_SatisfySharedContract() =>
            DocumentStorageClientContract.ProjectionAndKeyLookupAsync(_client);

        [TestMethod]
        public Task OwnedLookup_SatisfiesSharedContract() =>
            DocumentStorageClientContract.OwnedLookupAsync(_client);

        [TestMethod]
        public Task RawDocumentAndPage_SatisfySharedContract() =>
            DocumentStorageClientContract.RawDocumentAndPageAsync(_client);

        [TestMethod]
        public Task KnownEntityQueries_SatisfySharedContract() =>
            DocumentStorageClientContract.KnownEntityQueriesAsync(_client);

        [TestMethod]
        public Task SummaryQuery_SatisfiesSharedContract() =>
            DocumentStorageClientContract.SummaryQueryAsync(_client);

        [TestMethod]
        public async Task SummarySearchAndSort_AreAppliedBeforePaging()
        {
            foreach (var name in new[] { "Aardvark", "Brand A", "Brand B", "Brand C", "Brand [x]", "Zulu" })
            {
                await _client.CreateDocumentAsync(new ContractSummaryEntity
                {
                    Id = Guid.NewGuid().ToString("N").ToUpperInvariant(),
                    Key = Guid.NewGuid().ToString("N"),
                    Name = name,
                    EntityType = nameof(ContractSummaryEntity),
                    OwnerOrganization = EntityHeader.Create("ORG1", "Contract Org"),
                    Category = EntityHeader.Create("CAT-A", "CAT-A", "Category A")
                });
            }

            async Task<string[]> Page(string search, int index, bool descending)
            {
                var response = await _client.QuerySummaryAsync<ContractSummaryEntity>(
                    nameof(ContractSummaryEntity), entity => entity.OwnerOrganization.Id == "ORG1",
                    entity => entity.Name,
                    new ListRequest { SearchText = search, PageIndex = index, PageSize = 2, SortField = "name", SortDescending = descending }, false);
                return response.Model.Select(entity => entity.Name).ToArray();
            }

            CollectionAssert.AreEqual(new[] { "Brand A", "Brand B" }, await Page("bRaNd", 1, false));
            CollectionAssert.AreEqual(new[] { "Brand C", "Brand [x]" }, await Page("bRaNd", 2, false));
            CollectionAssert.AreEqual(new[] { "Brand [x]", "Brand C" }, await Page("brand", 1, true));
            CollectionAssert.AreEqual(new[] { "Brand [x]" }, await Page("[x]", 1, false));
            Assert.AreEqual(0, (await Page("impossible", 1, false)).Length);
        }

        [TestMethod]
        public Task QueryAll_SatisfiesSharedContract() =>
            DocumentStorageClientContract.QueryAllAsync(_client);
    }
}
