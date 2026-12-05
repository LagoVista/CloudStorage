using LagoVista.CloudStorage.Storage;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;

namespace LagoVista.StorageProvider.Tests.Postgres
{
    [TestClass]
    public class PostgresMetricsStoreUnitTests
    {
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
        public void MetricRecord_RejectsNullDimensionValues()
        {
            var dimensions = new Dictionary<string, object> { ["component"] = null };
            Assert.ThrowsException<ArgumentException>(() => new MetricRecord(
                "event-1", "ORG1", "build.completed",
                new DateTimeOffset(2026, 8, 26, 12, 0, 0, TimeSpan.Zero), dimensions));
        }
    }
}
