using LagoVista.CloudStorage.Storage;
using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using LagoVista.Core;
using LagoVista.Core.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using System;
using System.Reflection;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.StorageProvider.Tests.Mongo
{
    [TestClass]
    [DoNotParallelize]
    public sealed class VisitorFsmBsonRegistrationOrderTests
    {
        [TestInitialize]
        public void InitializeCloudStorageBsonSerializers()
        {
            // Match MongoMutableRecordStore constructor initialization before either test path.
            var serializationType = typeof(MongoApplicationDataStore).Assembly.GetType(
                "LagoVista.CloudStorage.Storage.StorageProviders.Mongo.MongoBsonSerialization", true);
            var configure = serializationType.GetMethod("Configure", BindingFlags.Public | BindingFlags.Static);
            Assert.IsNotNull(configure, "Expected actual CloudStorage Mongo BSON initialization.");
            configure.Invoke(null, null);
        }

        [TestMethod]
        public void ApplicationDataFirst_AllowsProviderOwnedVersionMetadata()
        {
            InvokeProviderCompatibility<DirectFirstState>();
            var record = BsonSerializer.Deserialize<DirectFirstState>(
                new BsonDocument { { "Key", "welcome" }, { "_storageVersion", "version-1" } });

            Assert.AreEqual("welcome", record.Key);
        }

        [TestMethod]
        public void NestedPersonaFirst_ExposesExistingClassMapCompatibilityGap()
        {
            // The persona/document path serializes an embedded FSM state before the
            // same CLR type is first used as a standalone ApplicationData record.
            new PersonaEnvelope
            {
                ResolvedState = new NestedFirstState
                {
                    Id = NormalizedId32.Factory(),
                    Organization = EntityHeader.Create("ORG1", "Test Org"),
                    Key = "welcome"
                }
            }.ToBsonDocument();

            Assert.IsTrue(BsonClassMap.IsClassMapRegistered(typeof(NestedFirstState)),
                "The persona path must initialize the nested state BSON class map.");

            // ApplicationData's current compatibility method returns immediately
            // when that class map already exists.
            InvokeProviderCompatibility<NestedFirstState>();

            Assert.ThrowsException<FormatException>(() =>
                BsonSerializer.Deserialize<NestedFirstState>(
                    new BsonDocument { { "Key", "welcome" }, { "_storageVersion", "version-1" } }));
        }

        [TestMethod]
        public void NestedPersonaFirst_ApplicationDataReadProjectionExcludesProviderMetadata()
        {
            new PersonaEnvelope
            {
                ResolvedState = new NestedFirstState
                {
                    Id = NormalizedId32.Factory(),
                    Organization = EntityHeader.Create("ORG1", "Test Org"),
                    Key = "welcome"
                }
            }.ToBsonDocument();
            InvokeProviderCompatibility<NestedFirstState>();

            var storeType = typeof(MongoApplicationDataStore).Assembly.GetType(
                "LagoVista.CloudStorage.Storage.StorageProviders.Mongo.MongoMutableRecordStore", true);
            var method = storeType.GetMethod("ApplicationDataReadProjection",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(method, "ApplicationData must define a provider-owned field read projection.");

            var projection = (ProjectionDefinition<NestedFirstState>)method
                .MakeGenericMethod(typeof(NestedFirstState)).Invoke(null, null);
            var rendered = projection.Render(new RenderArgs<NestedFirstState>(
                BsonSerializer.LookupSerializer<NestedFirstState>(), BsonSerializer.SerializerRegistry));
            Assert.AreEqual(0, rendered["_storageVersion"].AsInt32);
            Assert.AreEqual(0, rendered["_storageExpiresUtc"].AsInt32);

            // Simulate Mongo applying the exclusion projection before typed deserialization.
            var document = new BsonDocument { { "Key", "welcome" }, { "_storageVersion", "version-1" } };
            document.Remove("_storageVersion");
            var record = BsonSerializer.Deserialize<NestedFirstState>(document);
            Assert.AreEqual("welcome", record.Key);
        }

        [TestMethod]
        public async Task ConcurrentApplicationDataFirst_RegistersOneCompatibleMap()
        {
            Assert.IsFalse(BsonClassMap.IsClassMapRegistered(typeof(ConcurrentFirstState)));
            await InvokeConcurrently(() => InvokeProviderCompatibility<ConcurrentFirstState>());

            Assert.IsTrue(BsonClassMap.LookupClassMap(typeof(ConcurrentFirstState)).IgnoreExtraElements);
            var record = BsonSerializer.Deserialize<ConcurrentFirstState>(
                new BsonDocument { { "Key", "welcome" }, { "_storageVersion", "version-1" } });
            Assert.AreEqual("welcome", record.Key);
        }

        [TestMethod]
        public async Task ConcurrentProjectionFirst_RegistersOneCompatibleMap()
        {
            Assert.IsFalse(BsonClassMap.IsClassMapRegistered(typeof(ConcurrentProjection)));
            var method = typeof(MongoDocumentStorageClient).GetMethod("EnsureProjectionClassMap",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(method);
            var closedMethod = method.MakeGenericMethod(typeof(ConcurrentProjection));
            await InvokeConcurrently(() => closedMethod.Invoke(null, null));

            Assert.IsTrue(BsonClassMap.LookupClassMap(typeof(ConcurrentProjection)).IgnoreExtraElements);
            var record = BsonSerializer.Deserialize<ConcurrentProjection>(
                new BsonDocument { { "Key", "welcome" }, { "Unmapped", true } });
            Assert.AreEqual("welcome", record.Key);
        }

        private static async Task InvokeConcurrently(Action action)
        {
            const int callers = 16;
            using var barrier = new Barrier(callers);
            var tasks = Enumerable.Range(0, callers).Select(_ => Task.Factory.StartNew(() =>
            {
                if (!barrier.SignalAndWait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("Concurrent registration callers did not reach the barrier.");
                action();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
            await Task.WhenAll(tasks);
        }

        private sealed class ConcurrentFirstState : IApplicationDataRecord
        {
            public NormalizedId32 Id { get; set; }
            public EntityHeader Organization { get; set; }
            public UtcTimestamp CreationDate { get; set; }
            public UtcTimestamp LastUpdatedDate { get; set; }
            public string Key { get; set; }
        }

        private sealed class ConcurrentProjection
        {
            public string Key { get; set; }
        }

        private static void InvokeProviderCompatibility<TRecord>() where TRecord : class
        {
            var storeType = typeof(MongoApplicationDataStore).Assembly.GetType(
                "LagoVista.CloudStorage.Storage.StorageProviders.Mongo.MongoMutableRecordStore", true);
            var method = storeType.GetMethod("EnsureProviderOwnedExtraElementCompatibility",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(method, "Expected actual CloudStorage compatibility registration method.");
            method.MakeGenericMethod(typeof(TRecord)).Invoke(null, null);
        }

        private sealed class PersonaEnvelope
        {
            public NestedFirstState ResolvedState { get; set; }
        }

        private sealed class DirectFirstState : IApplicationDataRecord
        {
            public NormalizedId32 Id { get; set; }
            public EntityHeader Organization { get; set; }
            public UtcTimestamp CreationDate { get; set; }
            public UtcTimestamp LastUpdatedDate { get; set; }
            public string Key { get; set; }
        }

        private sealed class NestedFirstState : IApplicationDataRecord
        {
            public NormalizedId32 Id { get; set; }
            public EntityHeader Organization { get; set; }
            public UtcTimestamp CreationDate { get; set; }
            public UtcTimestamp LastUpdatedDate { get; set; }
            public string Key { get; set; }
        }
    }
}
