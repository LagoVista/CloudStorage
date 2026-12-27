using LagoVista.CloudStorage.Storage;
using LagoVista.CloudStorage.Storage.ConnectionSettings;
using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using LagoVista.CloudStorage.StorageProviders;
using LagoVista.Core;
using LagoVista.Core.Exceptions;
using LagoVista.Core.Models;
using Microsoft.Extensions.Configuration;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace LagoVista.StorageProvider.Tests.Mongo
{
    [TestClass]
    [TestCategory("Integration")]
    [DoNotParallelize]
    [TestCategory("Mongo")]
    [TestCategory("ApplicationData")]
    public sealed class MongoApplicationDataStoreIntegrationTests
    {
        private const string UserName = "nuviot-test";
        private const string Password = "nuviot-test-password";
        private const int Port = 27018;

        private IMongoClient _mongoClient;
        private ServiceProvider _serviceProvider;
        private IApplicationDataStore _store;
        private string _databaseName;

        [TestInitialize]
        public void Setup()
        {
            _databaseName = $"appdata_tests_{Guid.NewGuid():N}";
            var settings = new TestApplicationDataStorageSettings(_databaseName);

            var services = new ServiceCollection();
            services.ConfigureApplicationData<ApplicationRecord>(definition =>
            {
                definition.Index(x => x.Category);
                definition.Index(x => x.Reference.Id);
            });

            _serviceProvider = services.BuildServiceProvider();
            var clientFactory = new MongoStorageClientFactory();
            _store = new MongoApplicationDataStore(settings, clientFactory, _serviceProvider);
            _mongoClient = clientFactory.GetClient(settings.BuildConnectionString());
        }

        [TestCleanup]
        public async Task TearDownAsync()
        {
            if (_mongoClient != null && !String.IsNullOrWhiteSpace(_databaseName))
                await _mongoClient.DropDatabaseAsync(_databaseName);

            _serviceProvider?.Dispose();
        }

        [TestMethod]
        public async Task TrackedReplicationEntitiesRegisterAndTouchOnlySelectedMediaAndLibraries()
        {
            const string org = "ORG1";
            const string lib = "10000000000000000000000000000001";
            const string nextLib = "10000000000000000000000000000002";
            const string unrelatedLib = "10000000000000000000000000000003";
            const string one = "20000000000000000000000000000001";
            const string two = "20000000000000000000000000000002";
            const string unrelated = "20000000000000000000000000000003";
            const string missing = "20000000000000000000000000000004";
            const string video = "20000000000000000000000000000005";
            const string rootId = "30000000000000000000000000000001";
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
            {
                ["DefinitionRelease:Mode"] = "Exporter",
                ["DefinitionRelease:DevOrganizationId"] = org
            }).Build();
            var app = new TestApplicationDataStorageSettings(_databaseName);
            var docs = new MongoDocumentStorageConnectionSettings
            {
                DatabaseName = _databaseName, Hosts = app.Hosts, Port = app.Port, UserName = app.UserName,
                Password = app.Password, AuthenticationDatabase = app.AuthenticationDatabase
            };
            var tracker = new TrackedReplicationEntities(new MongoStorageClientFactory(), config, app, docs);
            var storage = tracker.MediaDocuments();
            BsonDocument Header(string id) => new BsonDocument("Id", id);
            BsonDocument Library(string id) => new BsonDocument("_id", id).Add("EntityType", "MediaLibrary")
                .Add("OwnerOrganization", Header(org)).Add("LastUpdatedDate", "2020-01-01T00:00:00Z");
            BsonDocument Media(string id, string library, string mime = "image/png") =>
                new BsonDocument("_id", id).Add("EntityType", "MediaResource").Add("OwnerOrganization", Header(org))
                    .Add("MediaLibrary", Header(library)).Add("MimeType", mime).Add("ContentSize", 100)
                    .Add("LastUpdatedDate", "2020-01-01T00:00:00Z");
            await storage.InsertManyAsync(new[] { Library(lib), Library(nextLib), Library(unrelatedLib),
                Media(one, lib), Media(two, lib), Media(unrelated, unrelatedLib), Media(video, unrelatedLib, "video/mp4") });
            var root = new BsonDocument("EditorialImages", new BsonArray { Header(one), Header(two), Header(one), Header(missing), Header(video) });
            var first = await tracker.RecordSavedAsync(org, "EntityBase", "VirtualTeamDepartment", rootId, root);
            CollectionAssert.AreEquivalent(new[] { one, two }, first.Media.ToArray());
            CollectionAssert.AreEqual(new[] { lib }, first.Libraries.ToArray());
            CollectionAssert.AreEqual(new[] { missing }, first.MissingMedia.ToArray());
            CollectionAssert.AreEqual(new[] { video }, first.ExcludedVideos.ToArray());
            Assert.AreEqual(200L, first.EstimatedBytes);
            var initial = await tracker.ReadAsync(org, "EntityBase", "MediaResource");
            Assert.AreEqual(2, initial.Count);
            var initialDate = initial.Single(x => x["RecordId"] == one)["LastUpdatedDate"];
            Assert.IsTrue(initialDate.ToUniversalTime() > new DateTime(2020, 1, 1));
            await Task.Delay(20);
            await tracker.RecordSavedAsync(org, "SQLServer", "ProductCategory", rootId, root);
            var repeated = await tracker.ReadAsync(org, "EntityBase", "MediaResource");
            Assert.AreEqual(initialDate, repeated.Single(x => x["RecordId"] == one)["LastUpdatedDate"]);
            Assert.AreEqual(0, (await tracker.ReadAsync(org, "SQLServer", "ProductCategory")).Count);
            Assert.AreEqual(0, (await tracker.ReadAsync("OTHER", "EntityBase", "MediaResource")).Count);
            Assert.IsFalse(await tracker.TouchAsync(org, "EntityBase", "MediaResource", unrelated));
            var libraryDate = (await tracker.ReadAsync(org, "EntityBase", "MediaLibrary")).Single()["LastUpdatedDate"];
            await Task.Delay(20);
            await tracker.RecordSavedAsync(org, "EntityBase", "MediaLibrary", lib, Library(lib));
            Assert.IsTrue((await tracker.ReadAsync(org, "EntityBase", "MediaLibrary")).Single()["LastUpdatedDate"].ToUniversalTime() >
                libraryDate.ToUniversalTime());
            Assert.AreEqual(initialDate, (await tracker.ReadAsync(org, "EntityBase", "MediaResource")).Single(x => x["RecordId"] == one)["LastUpdatedDate"]);
            await Task.Delay(20);
            await tracker.RecordSavedAsync(org, "EntityBase", "MediaResource", one, Media(one, nextLib));
            var libraries = await tracker.ReadAsync(org, "EntityBase", "MediaLibrary");
            CollectionAssert.AreEquivalent(new[] { lib, nextLib }, libraries.Select(x => x["RecordId"].AsString).ToArray());
            var delta = await tracker.ReadAsync(org, "EntityBase", "MediaResource",
                new DateTimeOffset(initial.Max(x => x["LastUpdatedDate"].ToUniversalTime()).AddMilliseconds(1)), DateTimeOffset.UtcNow.AddSeconds(1));
            CollectionAssert.AreEqual(new[] { one }, delta.Select(x => x["RecordId"].AsString).ToArray());
            await storage.InsertOneAsync(Media(missing, lib));
            var repaired = await tracker.RegisterAttachmentsAsync(org, root);
            Assert.AreEqual(0, repaired.MissingMedia.Count);
            Assert.AreEqual(3, (await tracker.ReadAsync(org, "EntityBase", "MediaResource")).Count);
        }

        [TestMethod]
        public async Task CrudQueryPagingAndDeterministicCollections_WorkEndToEnd()
        {
            var organization = EntityHeader.Create("ORG1", "Organization One");
            var first = CreateRecord(organization, "Bravo");
            var second = CreateRecord(organization, "Alpha");
            var other = new SecondApplicationRecord
            {
                Id = NormalizedId32.Factory(),
                Organization = organization,
                Value = "other"
            };

            await _store.InsertAsync(first);
            await _store.InsertAsync(second);
            await _store.InsertAsync(other);

            Assert.IsFalse(first.CreationDate.IsEmpty);
            Assert.IsFalse(first.LastUpdatedDate.IsEmpty);

            var originalCreated = first.CreationDate.ToString();
            var originalUpdated = first.LastUpdatedDate.ToString();
            var loaded = await _store.GetAsync<ApplicationRecord>(new StorageKey(first.Id.Value, organization.Id));
            Assert.IsNotNull(loaded);

            loaded.Name = "Charlie";
            await Task.Delay(10);
            await _store.UpdateAsync(loaded);

            var updated = await _store.GetAsync<ApplicationRecord>(new StorageKey(first.Id.Value, organization.Id));
            Assert.IsNotNull(updated);
            Assert.AreEqual(originalCreated, updated.CreationDate.ToString());
            Assert.AreNotEqual(originalUpdated, updated.LastUpdatedDate.ToString());

            var page1 = await _store.QueryAsync(new StorageQuery<ApplicationRecord>()
                .Where(x => x.Organization.Id, StorageFilterOperator.Equal, organization.Id)
                .Where(x => x.Reference.Id, StorageFilterOperator.Equal, "REF1")
                .OrderBy(x => x.Name)
                .WithPage(new StoragePageRequest(1)));

            Assert.AreEqual(1, page1.Items.Count);
            Assert.AreEqual("Alpha", page1.Items.Single().Name);
            Assert.IsTrue(page1.HasMoreRecords);
            Assert.IsFalse(String.IsNullOrWhiteSpace(page1.ContinuationToken));

            var page2 = await _store.QueryAsync(new StorageQuery<ApplicationRecord>()
                .Where(x => x.Organization.Id, StorageFilterOperator.Equal, organization.Id)
                .Where(x => x.Reference.Id, StorageFilterOperator.Equal, "REF1")
                .OrderBy(x => x.Name)
                .WithPage(new StoragePageRequest(1, page1.ContinuationToken)));

            Assert.AreEqual(1, page2.Items.Count);
            Assert.AreEqual("Charlie", page2.Items.Single().Name);

            var database = _mongoClient.GetDatabase(_databaseName);
            var collectionNames = (await database.ListCollectionNamesAsync()).ToList();
            CollectionAssert.Contains(collectionNames, StorageRecordIdentity.GetCollectionName<ApplicationRecord>());
            CollectionAssert.Contains(collectionNames, StorageRecordIdentity.GetCollectionName<SecondApplicationRecord>());

            var raw = database.GetCollection<BsonDocument>(StorageRecordIdentity.GetCollectionName<ApplicationRecord>());
            var indexNames = (await raw.Indexes.ListAsync()).ToList().Select(x => x["name"].AsString).ToList();
            CollectionAssert.Contains(indexNames, "ix_organization_id");
            CollectionAssert.Contains(indexNames, "ix_category");
            CollectionAssert.Contains(indexNames, "ix_reference_id");

            await _store.DeleteAsync<ApplicationRecord>(new StorageKey(first.Id.Value, organization.Id));
            var deleted = await _store.GetAsync<ApplicationRecord>(new StorageKey(first.Id.Value, organization.Id));
            Assert.IsNull(deleted);
        }

        [TestMethod]
        public async Task NestedStateClassMapFirst_ApplicationDataGetAndQueryIgnoreProviderMetadata()
        {
            var organization = EntityHeader.Create("ORG1", "Organization One");
            var state = new NestedStateRecord
            {
                Id = NormalizedId32.Factory(),
                Organization = organization,
                Key = "welcome"
            };

            // Match a persona document initializing the nested state BSON map first.
            new PersonaStateEnvelope { State = state }.ToBsonDocument();
            Assert.IsTrue(BsonClassMap.IsClassMapRegistered(typeof(NestedStateRecord)));

            await _store.InsertAsync(state);

            var raw = _mongoClient.GetDatabase(_databaseName)
                .GetCollection<BsonDocument>(StorageRecordIdentity.GetCollectionName<NestedStateRecord>());
            var document = await raw.Find(Builders<BsonDocument>.Filter.Empty).FirstOrDefaultAsync();
            Assert.IsTrue(document.Contains("_storageVersion"), "Concurrency metadata must be preserved in Mongo.");

            var loaded = await _store.GetAsync<NestedStateRecord>(new StorageKey(state.Id.Value, organization.Id));
            Assert.IsNotNull(loaded);
            Assert.AreEqual("welcome", loaded.Key);

            var results = await _store.QueryAsync(new StorageQuery<NestedStateRecord>()
                .Where(x => x.Organization.Id, StorageFilterOperator.Equal, organization.Id)
                .Where(x => x.Key, StorageFilterOperator.Equal, "welcome")
                .WithPage(new StoragePageRequest(3)));
            Assert.AreEqual(1, results.Items.Count);
            Assert.AreEqual(state.Id, results.Items.Single().Id);
            Assert.AreEqual(state.Key, results.Items.Single().Key);
        }

        [TestMethod]
        public async Task ConditionalMutation_RejectsStaleWriterAtomically()
        {
            var organization = EntityHeader.Create("ORG1", "Organization One");
            var record = CreateRecord(organization, "Initial");
            await _store.InsertAsync(record);

            var key = new StorageKey(record.Id.Value, organization.Id);
            var writerA = await _store.GetVersionedAsync<ApplicationRecord>(key);
            var writerB = await _store.GetVersionedAsync<ApplicationRecord>(key);

            Assert.IsNotNull(writerA);
            Assert.IsNotNull(writerB);
            Assert.AreEqual(writerA.ConcurrencyToken, writerB.ConcurrencyToken);

            writerA.Record.Name = "Writer A";
            writerB.Record.Name = "Writer B";

            var accepted = await _store.UpdateIfVersionAsync(writerA.Record, writerA.ConcurrencyToken);
            Assert.IsNotNull(accepted);
            Assert.AreNotEqual(writerA.ConcurrencyToken, accepted);

            await Assert.ThrowsExceptionAsync<RecordConflictException>(
                async () => await _store.UpdateIfVersionAsync(writerB.Record, writerB.ConcurrencyToken));

            var persisted = await _store.GetVersionedAsync<ApplicationRecord>(key);
            Assert.IsNotNull(persisted);
            Assert.AreEqual("Writer A", persisted.Record.Name);
            Assert.AreEqual(accepted, persisted.ConcurrencyToken);

            var missing = CreateRecord(organization, "Missing");
            await Assert.ThrowsExceptionAsync<RecordNotFoundException>(
                async () => await _store.UpdateIfVersionAsync(missing, writerA.ConcurrencyToken));

            var otherOrganization = EntityHeader.Create("ORG2", "Organization Two");
            var wrongTenantRecord = CreateRecord(otherOrganization, "Wrong Tenant");
            wrongTenantRecord.Id = record.Id;
            await Assert.ThrowsExceptionAsync<RecordNotFoundException>(
                async () => await _store.UpdateIfVersionAsync(wrongTenantRecord, accepted));
        }

        [TestMethod]
        public async Task ConditionalMutation_ConcurrentWritersAllowOnlyOneAcceptedValue()
        {
            var organization = EntityHeader.Create("ORG1", "Organization One");
            var record = CreateRecord(organization, "Initial");
            await _store.InsertAsync(record);

            var key = new StorageKey(record.Id.Value, organization.Id);
            var writerA = await _store.GetVersionedAsync<ApplicationRecord>(key);
            var writerB = await _store.GetVersionedAsync<ApplicationRecord>(key);
            writerA.Record.Name = "Writer A";
            writerB.Record.Name = "Writer B";

            var updates = await Task.WhenAll(
                TryUpdateAsync(writerA.Record, writerA.ConcurrencyToken),
                TryUpdateAsync(writerB.Record, writerB.ConcurrencyToken));

            Assert.AreEqual(1, updates.Count(succeeded => succeeded));
            Assert.AreEqual(1, updates.Count(succeeded => !succeeded));

            var persisted = await _store.GetVersionedAsync<ApplicationRecord>(key);
            Assert.IsTrue(persisted.Record.Name == "Writer A" || persisted.Record.Name == "Writer B");
        }

        [TestMethod]
        public async Task Insert_PreservesAuthoritativeSourceTimestamps()
        {
            var organization = EntityHeader.Create("ORG1", "Organization One");
            var record = CreateRecord(organization, "Imported");
            var created = UtcTimestamp.FromDateTime(DateTime.UtcNow.AddDays(-2));
            var updated = UtcTimestamp.FromDateTime(DateTime.UtcNow.AddDays(-1));
            record.CreationDate = created;
            record.LastUpdatedDate = updated;

            await _store.InsertAsync(record);

            var loaded = await _store.GetAsync<ApplicationRecord>(new StorageKey(record.Id.Value, organization.Id));
            Assert.IsNotNull(loaded);
            Assert.AreEqual(created.ToString(), loaded.CreationDate.ToString());
            Assert.AreEqual(updated.ToString(), loaded.LastUpdatedDate.ToString());
        }

        [TestMethod]
        public async Task CanonicalETag_UsesExactStorageTokenAndRejectsStaleOrMissingWrites()
        {
            var org = EntityHeader.Create("ORG1", "Organization One");
            var record = new TaggedApplicationRecord { Id = NormalizedId32.Factory(), Organization = org, ETag = "client-supplied", Value = "Initial" };
            await _store.InsertAsync(record);
            Assert.IsFalse(String.IsNullOrWhiteSpace(record.ETag));
            Assert.AreNotEqual("client-supplied", record.ETag);
            var key = new StorageKey(record.Id.Value, org.Id);
            var first = await _store.GetAsync<TaggedApplicationRecord>(key);
            var second = await _store.GetAsync<TaggedApplicationRecord>(key);
            Assert.AreEqual(record.ETag, first.ETag);
            Assert.AreEqual(first.ETag, second.ETag);
            var page = await _store.QueryAsync(new StorageQuery<TaggedApplicationRecord>().Where(x => x.Organization.Id, StorageFilterOperator.Equal, org.Id));
            Assert.AreEqual(first.ETag, page.Items.Single().ETag);
            var versioned = await _store.GetVersionedAsync<TaggedApplicationRecord>(key);
            Assert.AreEqual(first.ETag, versioned.ConcurrencyToken.Value);
            Assert.AreEqual(first.ETag, versioned.Record.ETag);

            var old = first.ETag;
            await _store.UpdateAsync(first); // No-op business update is still conditional.
            Assert.AreNotEqual(old, first.ETag);
            await Assert.ThrowsExceptionAsync<RecordConflictException>(() => _store.UpdateAsync(second));
            Assert.AreEqual(old, second.ETag);
            second.ETag = null;
            await Assert.ThrowsExceptionAsync<ArgumentException>(() => _store.UpdateAsync(second));
            Assert.IsNull(second.ETag);
            second.ETag = first.ETag;
            second.Organization = EntityHeader.Create("ORG2", "Other organization");
            await Assert.ThrowsExceptionAsync<RecordNotFoundException>(() => _store.UpdateAsync(second));
            Assert.AreEqual(first.ETag, second.ETag);

            var raw = _mongoClient.GetDatabase(_databaseName).GetCollection<BsonDocument>(StorageRecordIdentity.GetCollectionName<TaggedApplicationRecord>());
            var document = await raw.Find(Builders<BsonDocument>.Filter.Empty).SingleAsync();
            Assert.AreEqual(first.ETag, document["_storageVersion"].AsString);
            Assert.IsFalse(document.Contains("ETag"));
            Assert.AreEqual(first.ETag, (await _store.GetAsync<TaggedApplicationRecord>(key)).ETag);
        }

        [TestMethod]
        public async Task RetentionPolicy_UnsavedDefaultAndCanonicalETagRemainDistinct()
        {
            var org = EntityHeader.Create("ORG1", "Organization One");
            var policy = new StorageRetentionPolicyRecord { Id = NormalizedId32.Factory(), Organization = org };
            Assert.IsNull(policy.ETag);
            var key = new StorageKey(policy.Id.Value, org.Id);
            Assert.IsNull(await _store.GetAsync<StorageRetentionPolicyRecord>(key));
            await _store.InsertAsync(policy);
            Assert.IsFalse(String.IsNullOrWhiteSpace(policy.ETag));
            var old = policy.ETag;
            var loaded = await _store.GetAsync<StorageRetentionPolicyRecord>(key);
            Assert.AreEqual(old, loaded.ETag);
            loaded.Rules.Add(new StorageRetentionRule { RecordClass = StorageRecordClass.ApplicationData, Protected = true });
            await _store.UpdateAsync(loaded);
            Assert.AreNotEqual(old, loaded.ETag);
            await Assert.ThrowsExceptionAsync<RecordConflictException>(() => _store.UpdateAsync(policy));
            Assert.AreEqual(old, policy.ETag);
            Assert.AreEqual(loaded.ETag, (await _store.GetAsync<StorageRetentionPolicyRecord>(key)).ETag);
        }

        private sealed class TaggedApplicationRecord : IApplicationDataETagRecord
        {
            public NormalizedId32 Id { get; set; }
            public EntityHeader Organization { get; set; }
            public UtcTimestamp CreationDate { get; set; }
            public UtcTimestamp LastUpdatedDate { get; set; }
            public string ETag { get; set; }
            public string Value { get; set; }
        }

        private async Task<bool> TryUpdateAsync(ApplicationRecord record, ApplicationDataConcurrencyToken token)
        {
            try
            {
                await _store.UpdateIfVersionAsync(record, token);
                return true;
            }
            catch (RecordConflictException)
            {
                return false;
            }
        }

        private static ApplicationRecord CreateRecord(EntityHeader organization, string name)
        {
            return new ApplicationRecord
            {
                Id = NormalizedId32.Factory(),
                Organization = organization,
                Name = name,
                Category = "active",
                Reference = EntityHeader.Create("REF1", "Reference One")
            };
        }

        private sealed class TestApplicationDataStorageSettings : IApplicationDataStorageSettings
        {
            public TestApplicationDataStorageSettings(string databaseName)
            {
                DatabaseName = databaseName;
            }

            public System.Collections.Generic.IReadOnlyList<string> Hosts { get; } = new[] { "localhost" };
            public int Port => MongoApplicationDataStoreIntegrationTests.Port;
            public string UserName => MongoApplicationDataStoreIntegrationTests.UserName;
            public string Password => MongoApplicationDataStoreIntegrationTests.Password;
            public string AuthenticationDatabase => "admin";
            public string DatabaseName { get; }
            public string ReplicaSet => null;
            public bool UseTls => false;

            public bool DirectConnect => true;

            public string BuildConnectionString()
            {
                return $"mongodb://{Uri.EscapeDataString(UserName)}:{Uri.EscapeDataString(Password)}@localhost:{Port}/?authSource=admin";
            }
        }

        private sealed class PersonaStateEnvelope
        {
            public NestedStateRecord State { get; set; }
        }

        private sealed class NestedStateRecord : IApplicationDataRecord
        {
            public NormalizedId32 Id { get; set; }
            public EntityHeader Organization { get; set; }
            public UtcTimestamp CreationDate { get; set; }
            public UtcTimestamp LastUpdatedDate { get; set; }
            public string Key { get; set; }
        }

        private sealed class ApplicationRecord : IApplicationDataRecord
        {
            public NormalizedId32 Id { get; set; }
            public EntityHeader Organization { get; set; }
            public UtcTimestamp CreationDate { get; set; }
            public UtcTimestamp LastUpdatedDate { get; set; }
            public string Name { get; set; }
            public string Category { get; set; }
            public EntityHeader Reference { get; set; }
        }

        private sealed class SecondApplicationRecord : IApplicationDataRecord
        {
            public NormalizedId32 Id { get; set; }
            public EntityHeader Organization { get; set; }
            public UtcTimestamp CreationDate { get; set; }
            public UtcTimestamp LastUpdatedDate { get; set; }
            public string Value { get; set; }
        }
    }
}
