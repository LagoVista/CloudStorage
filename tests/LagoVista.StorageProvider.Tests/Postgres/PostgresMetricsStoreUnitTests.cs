using LagoVista.CloudStorage.Storage;
using LagoVista.CloudStorage.Storage.ConnectionSettings;
using LagoVista.Relational.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Moq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;

namespace LagoVista.StorageProvider.Tests.Postgres
{
    [TestClass]
    public class PostgresMetricsStoreUnitTests
    {
        [TestMethod]
        public void MetricsSettingsUseSameDatabaseAndSharedClusterCredentials()
        {
            foreach (var password in new[] { "test-dev-secret", "test-live-secret" })
            {
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                    new Dictionary<string, string>
                    {
                        ["ClusterPostgres:HostName"] = "postgres",
                        ["ClusterPostgres:Port"] = "5432",
                        ["ClusterPostgres:UserName"] = "app",
                        ["ClusterPostgres:Password"] = password,
                        ["ClusterPostgres:SchemaName"] = "public",
                        ["MetricsDB:InitialCatalog"] = "obsolete_catalog"
                    }).Build();
                var settings = new MetricsStorageSettings(configuration);
                Assert.AreEqual("kpi_metrics", settings.DatabaseName);
                Assert.AreEqual("postgres", settings.HostName);
                Assert.AreEqual(5432, settings.Port);
                Assert.AreEqual("app", settings.UserName);
                Assert.AreEqual(password, settings.Password);
                Assert.AreEqual("public", settings.SchemaName);
            }
        }

        [TestMethod]
        public async Task ExpiredEventsAreWarnedAndDroppedWithoutConnectingToDatabase()
        {
            var settings = new Mock<IMetricsStorageSettings>();
            settings.SetupGet(value => value.DatabaseName).Returns("unused");
            settings.SetupGet(value => value.SchemaName).Returns("public");
            var logger = new Mock<ILogger<PostgresMetricsStore>>();
            var store = new PostgresMetricsStore(settings.Object, logger.Object);
            var expired = new MetricRecord("expired-id", "ORG1", "build.completed", DateTimeOffset.UtcNow.AddHours(-48));

            await store.RecordAsync(expired);
            await store.RecordBatchAsync(new[] { expired });

            logger.Verify(value => value.Log(
                LogLevel.Warning,
                It.Is<EventId>(id => id.Id == 2401),
                It.Is<It.IsAnyType>((state, type) => state.ToString().Contains("expired-id") &&
                    state.ToString().Contains("ORG1") && state.ToString().Contains("build.completed")),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception, string>>()), Times.Exactly(2));
            settings.VerifyGet(value => value.HostName, Times.Never);
        }

        [TestMethod]
        public void MetricDefinition_DefaultsIdToStableMetricKey()
        {
            var definition = new MetricDefinition("build.completed", "Build Completed");
            Assert.AreEqual("build.completed", definition.Id);
        }

        [TestMethod]
        public void MetricDefinition_RejectsDuplicateDimensionKeys()
        {
            Assert.ThrowsException<ArgumentException>(() => new MetricDefinition(
                "build.completed",
                "Build Completed",
                dimensions: new[]
                {
                    new MetricDimensionDefinition("component", "Component"),
                    new MetricDimensionDefinition("component", "Component Name")
                }));
        }

        [TestMethod]
        public void MetricDimensionDefinition_RejectsNonCanonicalKeys()
        {
            Assert.ThrowsException<ArgumentException>(() => new MetricDimensionDefinition("1component", "Component"));
            Assert.ThrowsException<ArgumentException>(() => new MetricDimensionDefinition("component-name", "Component"));
        }

        [TestMethod]
        public void MetricQuery_RequiresUtcHourAlignedRange()
        {
            Assert.ThrowsException<ArgumentException>(() => new MetricQuery(
                "ORG1",
                "build.completed",
                new DateTimeOffset(2026, 8, 26, 12, 15, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 8, 26, 13, 0, 0, TimeSpan.Zero)));
        }

        [TestMethod]
        public void MetricRecord_DefaultsValueToOne_AndPreservesDecimalValues()
        {
            var timestamp = new DateTimeOffset(2026, 8, 26, 12, 0, 0, TimeSpan.Zero);
            var defaultValue = new MetricRecord("event-default", "ORG1", "build.completed", timestamp);
            var measuredValue = new MetricRecord("event-value", "ORG1", "build.completed", timestamp, value: 23.4567m);

            Assert.AreEqual(1m, defaultValue.Value);
            Assert.AreEqual(23.4567m, measuredValue.Value);
        }

        [TestMethod]
        public void MetricRecord_RejectsNullDimensionValues()
        {
            var dimensions = new Dictionary<string, object> { ["component"] = null };
            Assert.ThrowsException<ArgumentException>(() => new MetricRecord(
                "event-1", "ORG1", "build.completed",
                new DateTimeOffset(2026, 8, 26, 12, 0, 0, TimeSpan.Zero), dimensions));
        }
    }
}
