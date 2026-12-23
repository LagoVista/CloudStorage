using LagoVista.CloudStorage.DocumentDB;
using LagoVista.CloudStorage.Exceptions;
using LagoVista.CloudStorage.Models;
using LagoVista.CloudStorage.Storage.ConnectionSettings;
using LagoVista.CloudStorage.Storage.StorageProviders;
using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using LagoVista.Core.Exceptions;
using LagoVista.Core.Models;
using LagoVista.Core;
using LagoVista.Core.Models.UIMetaData;
using MongoDB.Bson;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace LagoVista.StorageProvider.Tests.Mongo
{
    [TestClass]
    [TestCategory("Integration")]
    [DoNotParallelize]
    [TestCategory("Mongo")]
    [TestCategory("MongoDocumentStorageDepth")]
    public sealed class MongoDocumentStorageClientDepthIntegrationTests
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
                DatabaseName = $"doc_depth_{Guid.NewGuid():N}"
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
        public async Task LegacyGuidEntity_CreateAndRepeatedUpdate_PreserveRelationalIdentity()
        {
            var guid = Guid.NewGuid();
            var entity = new MongoDepthLegacyGuidEntity
            {
                Id = guid.ToString("D"),
                EntityType = nameof(MongoDepthLegacyGuidEntity),
                Name = "New product"
            };
            await _client.CreateDocumentAsync(entity);
            await AssertLegacyIdentityRoundTrip(guid, guid.ToString("D"));
        }

        [TestMethod]
        public async Task LegacyGuidEntity_ExistingNormalizedAndDashedRecords_KeepTheirPhysicalId()
        {
            foreach (var dashed in new[] { true, false })
            {
                var guid = Guid.NewGuid();
                var physicalId = dashed ? guid.ToString("D") : guid.ToString("N").ToUpperInvariant();
                await _client.UpsertRawDocumentAsync(nameof(MongoDepthLegacyGuidEntity), physicalId,
                    new JObject { ["Name"] = "Existing product", ["StoredId"] = physicalId }.ToString());
                await AssertLegacyIdentityRoundTrip(guid, physicalId);
            }
        }

        private async Task AssertLegacyIdentityRoundTrip(Guid guid, string physicalId)
        {
            var relationalId = guid.ToString("D");
            var normalizedId = guid.ToString("N").ToUpperInvariant();
            var loaded = await _client.GetDocumentAsync<MongoDepthLegacyGuidEntity>(relationalId);
            Assert.AreEqual(relationalId, loaded.Id);
            Assert.AreEqual(normalizedId, ((EntityBase)loaded).Id.Value);

            var staleETag = loaded.ETag;
            loaded.Name = "Updated";
            // Cache/JSON round-trips can supply the relational identity even for a normalized physical record.
            loaded.Id = relationalId;
            await _client.UpsertDocumentAsync(loaded, staleETag);
            Assert.AreNotEqual(staleETag, loaded.ETag);
            await Assert.ThrowsExactlyAsync<ContentModifiedException>(() => _client.UpsertDocumentAsync(loaded, staleETag));

            var reopened = await _client.GetDocumentAsync<MongoDepthLegacyGuidEntity>(normalizedId);
            Assert.AreEqual("Updated", reopened.Name);
            reopened.Name = "Updated again";
            await _client.UpsertDocumentAsync(reopened);

            var final = await _client.GetDocumentAsync<MongoDepthLegacyGuidEntity>(relationalId);
            Assert.AreEqual("Updated again", final.Name);
            Assert.AreEqual(relationalId, final.Id);
            Assert.AreEqual(normalizedId, ((EntityBase)final).Id.Value);

            var collectionName = new DocumentCollectionNameResolver().Resolve(_settings.DatabaseName, typeof(MongoDepthLegacyGuidEntity), null);
            var collection = _cleanupClient.GetDatabase(_settings.DatabaseName).GetCollection<BsonDocument>(collectionName);
            var documents = await collection.Find(Builders<BsonDocument>.Filter.In("_id", new[] { relationalId, normalizedId })).ToListAsync();
            Assert.AreEqual(1, documents.Count);
            Assert.AreEqual(physicalId, documents.Single()["_id"].AsString);
            Assert.AreEqual(physicalId, documents.Single()["StoredId"].AsString);

            await Assert.ThrowsExactlyAsync<ContentModifiedException>(() => _client.CreateDocumentAsync(final));
        }

        [TestMethod]
        public async Task RuntimePatch_ExercisesSetAddRemoveConcurrencyAndMissingPaths()
        {
            var entityType = nameof(MongoDepthDocumentEntity);
            var id = NewId();
            var json = new JObject
            {
                ["id"] = id,
                ["EntityType"] = entityType,
                ["Key"] = $"depth-{id.ToLowerInvariant()}",
                ["Name"] = "Runtime Patch",
                ["OwnerOrganization"] = new JObject { ["Id"] = "ORG1", ["Text"] = "Organization One" },
                ["Detail"] = "Original",
                ["RemoveMe"] = "present"
            }.ToString();

            var write = await _client.UpsertRawDocumentAsync(entityType, id, json);
            var request = new PatchRequest
            {
                Id = id,
                EntityType = entityType,
                ETag = write.ETag,
                Steps = new[]
                {
                    new PatchStep { Op = PatchOp.Set, LogicalPath = "Detail", Value = JToken.FromObject("Patched") },
                    new PatchStep { Op = PatchOp.Add, LogicalPath = "AddedField", Value = JToken.FromObject("added") },
                    new PatchStep { Op = PatchOp.Remove, LogicalPath = "RemoveMe" }
                }
            };

            var result = await _client.PatchDocumentAsync(entityType, request);
            Assert.IsTrue(result.Successful);

            var patched = await _client.GetDocumentProjectionAsync<JObject>(entityType, id);
            Assert.AreEqual("Patched", patched.Value<string>("Detail"));
            Assert.AreEqual("added", patched.Value<string>("AddedField"));
            Assert.IsNull(patched["RemoveMe"]);
            Assert.AreNotEqual(write.ETag, patched.Value<string>("ETag"));

            await Assert.ThrowsExactlyAsync<ContentModifiedException>(() => _client.PatchDocumentAsync(entityType, new PatchRequest
            {
                Id = id,
                EntityType = entityType,
                ETag = write.ETag,
                Steps = new[] { new PatchStep { Op = PatchOp.Set, LogicalPath = "Detail", Value = JToken.FromObject("stale") } }
            }));

            await Assert.ThrowsExactlyAsync<RecordNotFoundException>(() => _client.PatchDocumentAsync(entityType, new PatchRequest
            {
                Id = NewId(),
                EntityType = entityType,
                Steps = new[] { new PatchStep { Op = PatchOp.Set, LogicalPath = "Detail", Value = JToken.FromObject("missing") } }
            }));

            await Assert.ThrowsExactlyAsync<RecordNotFoundException>(() => _client.PatchDocumentAsync(entityType, new PatchRequest
            {
                Id = NewId(),
                EntityType = entityType,
                ETag = write.ETag,
                Steps = new[] { new PatchStep { Op = PatchOp.Set, LogicalPath = "Detail", Value = JToken.FromObject("missing-with-etag") } }
            }));
        }

        [TestMethod]
        public async Task PagedQuery_ExercisesVisibilityFiltersAndPagingOverload()
        {
            var active = CreateEntity("keep", "Active", 1);
            var deleted = CreateEntity("keep", "Deleted", 2);
            deleted.IsDeleted = true;
            var draft = CreateEntity("keep", "Draft", 3);
            draft.IsDraft = true;

            await _client.CreateDocumentAsync(active);
            await _client.CreateDocumentAsync(deleted);
            await _client.CreateDocumentAsync(draft);

            var visible = await _client.QueryAsync<MongoDepthDocumentEntity>(item => item.Detail == "keep", new ListRequest { PageIndex = 1, PageSize = 10 });
            Assert.AreEqual(1, visible.Model.Count());
            Assert.AreEqual(active.Id, visible.Model.Single().Id);

            var all = await _client.QueryAsync<MongoDepthDocumentEntity>(item => item.Detail == "keep", new ListRequest { PageIndex = 1, PageSize = 10, ShowDeleted = true, ShowDrafts = true });
            Assert.AreEqual(3, all.Model.Count());
        }

        [TestMethod]
        public async Task GenericSort_ExercisesNonStringAscendingAndDescendingSorts()
        {
            await _client.CreateDocumentAsync(CreateEntity("sort", "Thirty", 30));
            await _client.CreateDocumentAsync(CreateEntity("sort", "Ten", 10));
            await _client.CreateDocumentAsync(CreateEntity("sort", "Twenty", 20));

            var ascending = await _client.QueryAsync<MongoDepthDocumentEntity, int>(item => item.Detail == "sort", item => item.SortOrder, new ListRequest { PageIndex = 1, PageSize = 10 }, false);
            CollectionAssert.AreEqual(new[] { 10, 20, 30 }, ascending.Model.Select(item => item.SortOrder).ToArray());

            var descending = await _client.QueryAsync<MongoDepthDocumentEntity, int>(item => item.Detail == "sort", item => item.SortOrder, new ListRequest { PageIndex = 1, PageSize = 10 }, true);
            CollectionAssert.AreEqual(new[] { 30, 20, 10 }, descending.Model.Select(item => item.SortOrder).ToArray());
        }

        [TestMethod]
        public async Task ListRequestSortField_ExercisesManagedAscendingDescendingAndPaging()
        {
            await _client.CreateDocumentAsync(CreateEntity("managed-sort", "Twenty-B", 20));
            await _client.CreateDocumentAsync(CreateEntity("managed-sort", "Ten", 10));
            await _client.CreateDocumentAsync(CreateEntity("managed-sort", "Thirty", 30));
            await _client.CreateDocumentAsync(CreateEntity("managed-sort", "Twenty-A", 20));

            var firstPage = await _client.QueryAsync<MongoDepthDocumentEntity>(
                item => item.Detail == "managed-sort",
                new ListRequest { PageIndex = 1, PageSize = 2, SortField = "SortOrder", SortDescending = false });
            var secondPage = await _client.QueryAsync<MongoDepthDocumentEntity>(
                item => item.Detail == "managed-sort",
                new ListRequest { PageIndex = 2, PageSize = 2, SortField = "SortOrder", SortDescending = false });

            CollectionAssert.AreEqual(new[] { 10, 20 }, firstPage.Model.Select(item => item.SortOrder).ToArray());
            CollectionAssert.AreEqual(new[] { 20, 30 }, secondPage.Model.Select(item => item.SortOrder).ToArray());
            Assert.AreEqual(4, firstPage.Model.Concat(secondPage.Model).Select(item => item.Id).Distinct().Count());

            var descending = await _client.QueryAsync<MongoDepthDocumentEntity>(
                item => item.Detail == "managed-sort",
                new ListRequest { PageIndex = 1, PageSize = 4, SortField = "sortorder", SortDescending = true });
            CollectionAssert.AreEqual(new[] { 30, 20, 20, 10 }, descending.Model.Select(item => item.SortOrder).ToArray());
        }

        [TestMethod]
        public async Task TypedProjectionLookups_ExerciseIdKeyOwnedAndNotFoundPaths()
        {
            var entity = CreateEntity("typed-projection", "Typed Projection", 42);
            await _client.CreateDocumentAsync(entity);

            var byId = await _client.GetDocumentProjectionAsync<MongoDepthProjection>(entity.Id.Value);
            Assert.IsNotNull(byId);
            Assert.AreEqual(entity.Id.Value, byId.Id);
            Assert.AreEqual(entity.Key.Value, byId.Key);
            Assert.AreEqual("typed-projection", byId.Detail);

            var byEntityId = await _client.GetDocumentProjectionAsync<MongoDepthProjection>(nameof(MongoDepthDocumentEntity), entity.Id.Value);
            Assert.IsNotNull(byEntityId);
            Assert.AreEqual(entity.Id.Value, byEntityId.Id);

            var byKey = await _client.GetDocumentProjectionByKeyAsync<MongoDepthProjection>(nameof(MongoDepthDocumentEntity), entity.Key, "ORG1");
            Assert.IsNotNull(byKey);
            Assert.AreEqual(entity.Id.Value, byKey.Id);

            var owned = await _client.GetOwnedDocumentProjectionAsync<MongoDepthProjection>(entity.Id.Value, "ORG1", throwOnNotFound: false);
            Assert.IsNotNull(owned);
            Assert.AreEqual(entity.Id.Value, owned.Id);

            Assert.IsNull(await _client.GetDocumentProjectionAsync<MongoDepthProjection>(nameof(MongoDepthDocumentEntity), NewId(), throwOnNotFound: false));
            Assert.IsNull(await _client.GetDocumentProjectionByKeyAsync<MongoDepthProjection>(nameof(MongoDepthDocumentEntity), "missing-key", "ORG1", throwOnNotFound: false));
            Assert.IsNull(await _client.GetOwnedDocumentProjectionAsync<MongoDepthProjection>(entity.Id.Value, "OTHERORG", throwOnNotFound: false));
            await Assert.ThrowsExactlyAsync<RecordNotFoundException>(() => _client.GetDocumentProjectionAsync<MongoDepthProjection>(NewId()));
        }

        [TestMethod]
        public async Task JObjectSyncUpsert_ExercisesInsertUpdateAndStaleConcurrency()
        {
            var id = NewId();
            var entityType = nameof(MongoDepthDocumentEntity);
            var document = new JObject
            {
                ["id"] = id,
                ["EntityType"] = entityType,
                ["Key"] = $"sync-{id.ToLowerInvariant()}",
                ["Name"] = "Sync Upsert",
                ["OwnerOrganization"] = new JObject { ["Id"] = "ORG1", ["Text"] = "Organization One" },
                ["Detail"] = "Initial"
            };

            var inserted = await _client.UpsertDocumentAsync(document);
            Assert.AreEqual(id, inserted.Id);
            Assert.AreEqual(201, inserted.StatusCode);
            Assert.IsFalse(String.IsNullOrWhiteSpace(inserted.ETag));

            document["Detail"] = "Updated";
            document["_etag"] = "legacy-system-etag";
            var updated = await _client.UpsertDocumentAsync(document, inserted.ETag);
            Assert.AreEqual(id, updated.Id);
            Assert.AreEqual(200, updated.StatusCode);
            Assert.AreNotEqual(inserted.ETag, updated.ETag);

            var loaded = await _client.GetDocumentProjectionAsync<JObject>(entityType, id);
            Assert.AreEqual("Updated", loaded.Value<string>("Detail"));
            Assert.AreEqual(updated.ETag, loaded.Value<string>("ETag"));
            Assert.IsNull(loaded["_etag"]);

            await Assert.ThrowsExactlyAsync<ContentModifiedException>(() => _client.UpsertDocumentAsync(document, inserted.ETag));
        }

        [TestMethod]
        public async Task KnownEntityUtilityQueries_AllMongoBranchesExecuteWithValidSyntax()
        {
            var entityType = nameof(MongoDepthDocumentEntity);

            await AssertEmptyAsync(DocumentQueryType.EntityUtilsReadyChecklistCandidates, ChecklistRequest(DocumentQueryType.EntityUtilsReadyChecklistCandidates, entityType).WithParameter("maxItems", 10));
            await AssertCountAsync(DocumentQueryType.EntityUtilsReadyChecklistCount, ChecklistRequest(DocumentQueryType.EntityUtilsReadyChecklistCount, entityType));
            await AssertEmptyAsync(DocumentQueryType.EntityUtilsBlockedChecklistCandidates, ChecklistRequest(DocumentQueryType.EntityUtilsBlockedChecklistCandidates, entityType).WithParameter("maxItems", 10));
            await AssertEmptyAsync(DocumentQueryType.EntityUtilsCompletedChecklistCandidates, CompletedChecklistRequest(DocumentQueryType.EntityUtilsCompletedChecklistCandidates, entityType).WithParameter("maxItems", 10));
            await AssertCountAsync(DocumentQueryType.EntityUtilsCompletedChecklistCount, CompletedChecklistRequest(DocumentQueryType.EntityUtilsCompletedChecklistCount, entityType));
            await AssertEmptyAsync(DocumentQueryType.EntityUtilsDocumentsByFieldValue, BaseRequest(DocumentQueryType.EntityUtilsDocumentsByFieldValue, entityType).WithParameter("fieldName", "Detail").WithParameter("value", "never-match"));
            await AssertEmptyAsync(DocumentQueryType.EntityUtilsDocumentsByStatusIds, BaseRequest(DocumentQueryType.EntityUtilsDocumentsByStatusIds, entityType).WithParameter("statusIds", new List<string> { "ACTIVE" }).WithParameter("maxItems", 10));
            await AssertEmptyAsync(DocumentQueryType.EntityUtilsDocumentsWithEmptyField, BaseRequest(DocumentQueryType.EntityUtilsDocumentsWithEmptyField, entityType).WithParameter("fieldName", "Description").WithParameter("maxItems", 10));
            await AssertEmptyAsync(DocumentQueryType.EntityUtilsDocumentsByType, BaseRequest(DocumentQueryType.EntityUtilsDocumentsByType, entityType));
            await AssertEmptyAsync(DocumentQueryType.EntityUtilsDocumentById, BaseRequest(DocumentQueryType.EntityUtilsDocumentById, entityType).WithParameter("entityId", NewId()));
            await AssertCountAsync(DocumentQueryType.EntityUtilsCountByType, BaseRequest(DocumentQueryType.EntityUtilsCountByType, entityType));
            await AssertEmptyAsync(DocumentQueryType.CustomerIndustryNicheSalesStageCounts, new DocumentQueryRequest(DocumentQueryType.CustomerIndustryNicheSalesStageCounts).WithParameter("orgId", "ORG1"));
        }

        [TestMethod]
        public async Task KnownPreparationAndEntityListQueries_AllMongoPipelinesExecuteWithValidSyntax()
        {
            var entityType = nameof(MongoDepthDocumentEntity);

            await AssertEmptyAsync(DocumentQueryType.EntityPreparationCandidateById, BaseRequest(DocumentQueryType.EntityPreparationCandidateById, entityType).WithParameter("entityId", NewId()));
            await AssertEmptyAsync(DocumentQueryType.EntityPreparationCandidatesByType, BaseRequest(DocumentQueryType.EntityPreparationCandidatesByType, entityType));
            await AssertEmptyAsync(DocumentQueryType.IncompleteEntityPreparationCandidatesByType, BaseRequest(DocumentQueryType.IncompleteEntityPreparationCandidatesByType, entityType).WithParameter("maxItems", 10));
            await AssertEmptyAsync(DocumentQueryType.EntityListItems, EntityListRequest(DocumentQueryType.EntityListItems, entityType));
            await AssertEmptyAsync(DocumentQueryType.EntityListHeaders, EntityListRequest(DocumentQueryType.EntityListHeaders, entityType));
            await AssertEmptyAsync(DocumentQueryType.EntityListCategories, EntityListRequest(DocumentQueryType.EntityListCategories, entityType));
        }

        private async Task AssertEmptyAsync(DocumentQueryType queryType, DocumentQueryRequest request)
        {
            var results = (await _client.QueryKnownAsync<JObject>(nameof(MongoDepthDocumentEntity), request)).ToList();
            Assert.AreEqual(0, results.Count, $"{queryType} should execute successfully against an empty collection.");
        }

        private async Task AssertCountAsync(DocumentQueryType queryType, DocumentQueryRequest request)
        {
            var results = (await _client.QueryKnownAsync<DocumentCountResult>(nameof(MongoDepthDocumentEntity), request)).ToList();
            Assert.AreEqual(1, results.Count, $"{queryType} should return its count envelope.");
            Assert.AreEqual(0, results[0].Count);
        }

        private static DocumentQueryRequest BaseRequest(DocumentQueryType queryType, string entityType) => new DocumentQueryRequest(queryType).WithParameter("entityType", entityType).WithParameter("orgId", "ORG1");

        private static DocumentQueryRequest ChecklistRequest(DocumentQueryType queryType, string entityType) => BaseRequest(queryType, entityType).WithParameter("requiredStepKeys", new List<string> { "prerequisite" }).WithParameter("targetStepKeys", new List<string> { "target" });

        private static DocumentQueryRequest CompletedChecklistRequest(DocumentQueryType queryType, string entityType) => BaseRequest(queryType, entityType).WithParameter("stepKeys", new List<string> { "complete" });

        private static DocumentQueryRequest EntityListRequest(DocumentQueryType queryType, string entityType)
        {
            return BaseRequest(queryType, entityType)
                .WithParameter("showDeleted", false)
                .WithParameter("showDrafts", false)
                .WithParameter("categoryKey", String.Empty)
                .WithParameter("statusKey", String.Empty)
                .WithParameter("labelKey", String.Empty)
                .WithParameter("searchText", String.Empty)
                .WithParameter("orderBy", 0)
                .WithParameter("descending", false)
                .WithParameter("pageIndex", 1)
                .WithParameter("pageSize", 10);
        }

        private static MongoDepthDocumentEntity CreateEntity(string detail, string name, int sortOrder)
        {
            var id = NewId();
            return new MongoDepthDocumentEntity
            {
                Id = id,
                Key = $"depth-{id.ToLowerInvariant()}",
                Name = name,
                EntityType = nameof(MongoDepthDocumentEntity),
                OwnerOrganization = EntityHeader.Create("ORG1", "Organization One"),
                Detail = detail,
                SortOrder = sortOrder
            };
        }

        private static string NewId() => Guid.NewGuid().ToString("N").ToUpperInvariant();
    }

    // Mirrors the ProductEntity legacy GUID contract without a dependency on Products.
    [AllowLegacyGuidDocumentId]
    internal sealed class MongoDepthLegacyGuidEntity : EntityBase
    {
        public new string Id
        {
            get => Guid.Parse(StoredId).ToString("D");
            set => StoredId = Guid.Parse(value).ToString("D");
        }
    }

    internal sealed class MongoDepthDocumentEntity : EntityBase
    {
        public string Detail { get; set; }
        public int SortOrder { get; set; }
    }

    internal sealed class MongoDepthProjection
    {
        public string Id { get; set; }
        public string EntityType { get; set; }
        public string Key { get; set; }
        public EntityHeader OwnerOrganization { get; set; }
        public string Detail { get; set; }
    }
}
