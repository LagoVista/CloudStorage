using LagoVista.CloudStorage.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.StorageProvider.Tests.Postgres
{
    [TestClass]
    public class TypedMetricTests
    {
        public sealed class BuildDimensions
        {
            [MetricDimension("component", "Component")]
            public string Component { get; set; }

            [MetricDimension("success", "Success")]
            public bool Success { get; set; }

            [MetricDimension("duration", "Duration", Groupable = false)]
            public decimal? Duration { get; set; }

            [MetricDimension("detail", "Detail", Optional = true)]
            public string Detail { get; set; }
        }

        public sealed class BuildCompletedMetric : Metric<BuildDimensions>
        {
            public BuildCompletedMetric(IMetricsStore store)
                : base(store, "build-completed", "Build Completed", category: "engineering") { }
        }

        public sealed class EmptyDimensions { }

        public sealed class EmptyMetric : Metric<EmptyDimensions>
        {
            public EmptyMetric(IMetricsStore store)
                : base(store, "empty-metric", "Empty Metric") { }
        }

        [TestMethod]
        public async Task DeclarationAndRecordingShareTheSameKeysAndTypes()
        {
            var store = new Mock<IMetricsStore>();
            MetricRecord recorded = null;
            store.Setup(s => s.RecordAsync(It.IsAny<MetricRecord>(), It.IsAny<CancellationToken>()))
                .Callback<MetricRecord, CancellationToken>((record, _) => recorded = record)
                .Returns(Task.CompletedTask);
            var services = new ServiceCollection();
            services.AddScoped<IMetricsStore>(_ => store.Object);
            services.AddMetric<BuildCompletedMetric>();
            services.AddMetric<BuildCompletedMetric>();
            using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();

            var metric = scope.ServiceProvider.GetRequiredService<BuildCompletedMetric>();
            var declaration = scope.ServiceProvider.GetServices<IMetricDeclaration>().Single();
            Assert.AreSame(metric.Definition, declaration.Definition);
            Assert.IsTrue(declaration.Definition.IsReadOnly);
            Assert.AreEqual(32, declaration.Definition.Id.Length);
            Assert.AreEqual(new BuildCompletedMetric(store.Object).Definition.Id, declaration.Definition.Id);
            Assert.AreEqual(MetricDimensionValueType.Boolean, declaration.Definition.Dimensions.Single(d => d.Key == "success").ValueType);
            Assert.AreEqual(MetricDimensionValueType.Number, declaration.Definition.Dimensions.Single(d => d.Key == "duration").ValueType);
            Assert.IsFalse(declaration.Definition.Dimensions.Single(d => d.Key == "duration").Groupable);
            var timestamp = DateTimeOffset.UtcNow;
            await metric.RecordAsync("event-1", "ORG1", timestamp, new BuildDimensions { Component = "api", Success = true });
            Assert.AreEqual("build-completed", recorded.Metric);
            Assert.AreEqual("event-1", recorded.EventId);
            Assert.AreEqual("ORG1", recorded.OrganizationId);
            Assert.AreEqual(timestamp, recorded.Timestamp);
            Assert.AreEqual(1m, recorded.Value);
            Assert.AreEqual(2, recorded.Dimensions.Count);
            Assert.AreEqual("api", recorded.Dimensions["component"]);
            Assert.AreEqual(true, recorded.Dimensions["success"]);

            await metric.RecordAsync("event-2", "ORG1", timestamp,
                new BuildDimensions { Component = "api", Success = false, Duration = 2.75m }, value: 3.25m);
            Assert.AreEqual(3.25m, recorded.Value);
            Assert.AreEqual(2.75m, recorded.Dimensions["duration"]);
            store.Verify(s => s.RegisterDefinitionAsync(It.IsAny<MetricDefinition>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestMethod]
        public async Task RequiredDimensionsRejectNullAndEmptyDeclarationsAreSupported()
        {
            var store = new Mock<IMetricsStore>();
            store.Setup(s => s.RecordAsync(It.IsAny<MetricRecord>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            var metric = new BuildCompletedMetric(store.Object);
            Assert.ThrowsException<ArgumentException>(() => metric.RecordAsync("event", "ORG", DateTimeOffset.UtcNow, new BuildDimensions()));
            var empty = new EmptyMetric(store.Object);
            Assert.AreEqual(0, empty.Definition.Dimensions.Count);
            await empty.RecordAsync("event", "ORG", DateTimeOffset.UtcNow, new EmptyDimensions());
            store.Verify(s => s.RecordAsync(It.Is<MetricRecord>(r => r.Metric == "empty-metric" && r.Dimensions.Count == 0),
                It.IsAny<CancellationToken>()), Times.Once);
        }
    }
}
