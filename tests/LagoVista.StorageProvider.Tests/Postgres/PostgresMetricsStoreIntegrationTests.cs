using LagoVista.CloudStorage.Storage;
using LagoVista.CloudStorage.Storage.ConnectionSettings;
using LagoVista.Relational.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace LagoVista.StorageProvider.Tests.Postgres
{
    [TestClass]
    [TestCategory("Integration")]
    [DoNotParallelize]
    [TestCategory("PostgresMetrics")]
    public class PostgresMetricsStoreIntegrationTests
    {
        [TestMethod]
        public async Task DefinitionRegistration_AndBothHypertables_SatisfyContract()
        {
            var settings = CreateSettings();
            await using var schema = await TestSchema.CreateAsync(settings);
            using var services = CreateServices(settings);
            var store = services.GetRequiredService<IMetricsStore>();

            Assert.IsInstanceOfType<PostgresMetricsStore>(store);
            var definition = CreateDefinition();
            await store.RegisterDefinitionAsync(definition);

            var byKey = await store.GetDefinitionAsync(definition.Key);
            Assert.IsNotNull(byKey);
            Assert.AreEqual(definition.Id, byKey.Id);
            Assert.AreEqual(definition.Name, byKey.Name);
            Assert.AreEqual(definition.Summary, byKey.Summary);
            Assert.AreEqual(definition.Help, byKey.Help);
            Assert.AreEqual(definition.Icon, byKey.Icon);
            Assert.AreEqual(definition.Description, byKey.Description);
            Assert.AreEqual(definition.Category, byKey.Category);
            Assert.AreEqual(definition.CategoryName, byKey.CategoryName);
            Assert.AreEqual(definition.IsReadOnly, byKey.IsReadOnly);
            Assert.AreEqual(7, byKey.Dimensions.Count);
            var listed = await store.ListDefinitionsAsync();
            Assert.IsTrue(listed.Any(item => item.Key == definition.Key));
            Assert.IsTrue(await store.DeleteDefinitionAsync(definition.Key));
            Assert.IsNull(await store.GetDefinitionAsync(definition.Key));
            Assert.AreEqual(MetricDimensionValueType.Number, byKey.Dimensions.Single(dimension => dimension.Key == "attempt").ValueType);
            Assert.IsFalse(byKey.Dimensions.Single(dimension => dimension.Key == "executionId").Groupable);

            await using var connection = await OpenConnectionAsync(settings);
            await using var command = new NpgsqlCommand("""
                SELECT
                    EXISTS (SELECT 1 FROM timescaledb_information.hypertables WHERE hypertable_schema = @schema AND hypertable_name = 'metrics')
                    AND EXISTS (SELECT 1 FROM timescaledb_information.hypertables WHERE hypertable_schema = @schema AND hypertable_name = 'metrics_rollup')
                    AND to_regclass(format('%I.%I', @schema, 'metrics_definition')) IS NOT NULL
                """, connection);
            command.Parameters.AddWithValue("schema", settings.SchemaName);
            Assert.IsTrue(Convert.ToBoolean(await command.ExecuteScalarAsync()));
        }

        [TestMethod]
        public async Task Recording_Idempotency_DimensionGrouping_AndLateEvents_SatisfyContract()
        {
            var settings = CreateSettings();
            await using var schema = await TestSchema.CreateAsync(settings);
            using var services = CreateServices(settings);
            var store = services.GetRequiredService<IMetricsStore>();
            var definition = CreateDefinition();
            await store.RegisterDefinitionAsync(definition);

            var start = CurrentUtcHour();
            var first = CreateRecord("event-1", "ORG1", definition.Key, start.AddMinutes(5), "api-host", "success", "east", 1, false);
            var second = CreateRecord("event-2", "ORG1", definition.Key, start.AddMinutes(10), "api-host", "failed", "east", 2, true);
            var third = CreateRecord("event-3", "ORG1", definition.Key, start.AddMinutes(20), "portal-host", "success", "west", 1, false);

            await store.RecordAsync(first);
            await store.RecordAsync(first); // Exact retry is a no-op.
            await store.RecordBatchAsync(new[] { second, third });

            var beforeRollup = await QueryAsync(store, "ORG1", definition.Key, start, start.AddHours(1),
                new[] { new MetricDimensionFilter("result", "success") }, new[] { "component" });
            Assert.AreEqual(2, beforeRollup.Values.Count);
            AssertDimensionCount(beforeRollup, "api-host", 1);
            AssertDimensionCount(beforeRollup, "portal-host", 1);

            var allBeforeRollup = await QueryAsync(store, "ORG1", definition.Key, start, start.AddHours(1), null, new[] { "component" });
            AssertDimensionCount(allBeforeRollup, "api-host", 2);
            AssertDimensionCount(allBeforeRollup, "portal-host", 1);

            var typedFilter = await QueryAsync(store, "ORG1", definition.Key, start, start.AddHours(1),
                new[] { new MetricDimensionFilter("attempt", 2), new MetricDimensionFilter("cached", true) },
                new[] { "component" });
            Assert.AreEqual(1, typedFilter.Values.Count);
            AssertDimensionCount(typedFilter, "api-host", 1);

            Assert.AreEqual(3, await store.ProcessHourlyRollupsAsync(start.AddHours(1).UtcDateTime, 100));
            var afterRollup = await QueryAsync(store, "ORG1", definition.Key, start, start.AddHours(1),
                new[] { new MetricDimensionFilter("result", "success") }, new[] { "component" });
            AssertDimensionCount(afterRollup, "api-host", 1);
            AssertDimensionCount(afterRollup, "portal-host", 1);

            var late = CreateRecord("event-4", "ORG1", definition.Key, start.AddMinutes(45), "api-host", "success", "east", 3, false);
            await store.RecordAsync(late);
            var withLateEvent = await QueryAsync(store, "ORG1", definition.Key, start, start.AddHours(1),
                new[] { new MetricDimensionFilter("result", "success") }, new[] { "component" });
            AssertDimensionCount(withLateEvent, "api-host", 2);
            AssertDimensionCount(withLateEvent, "portal-host", 1);

            Assert.AreEqual(1, await store.ProcessHourlyRollupsAsync(start.AddHours(1).UtcDateTime, 100));
            await store.RecordAsync(first); // Retry after rollup must not increment the aggregate.
            var afterLateRollup = await QueryAsync(store, "ORG1", definition.Key, start, start.AddHours(1),
                new[] { new MetricDimensionFilter("result", "success") }, new[] { "component" });
            AssertDimensionCount(afterLateRollup, "api-host", 2);
            AssertDimensionCount(afterLateRollup, "portal-host", 1);
        }


        [TestMethod]
        public async Task NumericValues_ArePreservedAcrossRawQueriesRollupsAndIdempotentRetries()
        {
            var settings = CreateSettings();
            await using var schema = await TestSchema.CreateAsync(settings);
            using var services = CreateServices(settings);
            var store = services.GetRequiredService<IMetricsStore>();
            var definition = CreateDefinition();
            await store.RegisterDefinitionAsync(definition);

            var start = CurrentUtcHour();
            var dimensions = new Dictionary<string, object>
            {
                ["component"] = "api-host",
                ["buildTarget"] = "dotnet-app",
                ["result"] = "success",
                ["region"] = "east",
                ["attempt"] = 1,
                ["cached"] = false
            };
            var defaultValue = new MetricRecord("default-value", "ORG1", definition.Key, start.AddMinutes(5), dimensions);
            var fractionalValue = new MetricRecord("fractional-value", "ORG1", definition.Key, start.AddMinutes(10), dimensions, 23.45m);
            var secondFraction = new MetricRecord("second-fraction", "ORG1", definition.Key, start.AddMinutes(15), dimensions, 0.55m);

            await store.RecordBatchAsync(new[] { defaultValue, fractionalValue, secondFraction });

            var beforeRollup = await QueryAsync(store, "ORG1", definition.Key, start, start.AddHours(1), null, new[] { "component" });
            Assert.AreEqual(3L, beforeRollup.Values.Single().Count);
            Assert.AreEqual(25.00m, beforeRollup.Values.Single().Value);

            Assert.AreEqual(3, await store.ProcessHourlyRollupsAsync(start.AddHours(1).UtcDateTime, 100));

            var afterRollup = await QueryAsync(store, "ORG1", definition.Key, start, start.AddHours(1), null, new[] { "component" });
            Assert.AreEqual(3L, afterRollup.Values.Single().Count);
            Assert.AreEqual(25.00m, afterRollup.Values.Single().Value);

            await store.RecordAsync(fractionalValue); // Exact retry after rollup is still a no-op.
            var afterRetry = await QueryAsync(store, "ORG1", definition.Key, start, start.AddHours(1), null, new[] { "component" });
            Assert.AreEqual(3L, afterRetry.Values.Single().Count);
            Assert.AreEqual(25.00m, afterRetry.Values.Single().Value);

            var conflictingValue = new MetricRecord(
                "fractional-value", "ORG1", definition.Key, start.AddMinutes(10), dimensions, 23.46m);
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => store.RecordAsync(conflictingValue));
        }

        [TestMethod]
        public async Task DailyReporting_CollapsesDifferentHourlyBuckets()
        {
            var settings = CreateSettings();
            await using var schema = await TestSchema.CreateAsync(settings);
            using var services = CreateServices(settings);
            var store = services.GetRequiredService<IMetricsStore>();
            var definition = CreateDefinition();
            await store.RegisterDefinitionAsync(definition);

            var start = CurrentUtcHour().AddHours(-2);
            await store.RecordBatchAsync(new[]
            {
                CreateRecord("daily-1", "ORG1", definition.Key, start.AddMinutes(10), "api-host", "success", "east", 1, false, 2.25m),
                CreateRecord("daily-2", "ORG1", definition.Key, start.AddHours(1).AddMinutes(10), "api-host", "success", "east", 2, false, 3.25m)
            });
            Assert.AreEqual(1, await store.ProcessHourlyRollupsAsync(start.AddHours(1).UtcDateTime, 100));

            var daily = await store.QueryAsync(new MetricQuery(
                "ORG1", definition.Key, start, start.AddHours(2), MetricBucket.Day,
                groupByDimensions: new[] { "component" }));

            Assert.AreEqual(1, daily.Values.Count);
            Assert.AreEqual(2L, daily.Values.Single().Count);
            Assert.AreEqual(5.50m, daily.Values.Single().Value);
            Assert.AreEqual("api-host", daily.Values.Single().Dimensions["component"]);
        }

        [TestMethod]
        public async Task ConcurrentRollups_DoNotDoubleCount()
        {
            var settings = CreateSettings();
            await using var schema = await TestSchema.CreateAsync(settings);
            using var services = CreateServices(settings);
            var store = services.GetRequiredService<IMetricsStore>();
            var definition = CreateDefinition();
            await store.RegisterDefinitionAsync(definition);

            var start = CurrentUtcHour();
            var events = Enumerable.Range(0, 50)
                .Select(index => CreateRecord($"event-{index}", "ORG1", definition.Key, start.AddMinutes(index), "api-host", "success", "east", index, false))
                .ToArray();
            await store.RecordBatchAsync(events);

            var results = await Task.WhenAll(
                store.ProcessHourlyRollupsAsync(start.AddHours(1).UtcDateTime, 25),
                store.ProcessHourlyRollupsAsync(start.AddHours(1).UtcDateTime, 25));
            Assert.AreEqual(50, results.Sum());

            var query = await QueryAsync(store, "ORG1", definition.Key, start, start.AddHours(1), null, new[] { "component" });
            Assert.AreEqual(1, query.Values.Count);
            Assert.AreEqual(50L, query.Values.Single().Count);
        }

        [TestMethod]
        public async Task Retention_DeletesOnlyRolledUpEvents_AndLeavesHistoricalCounts()
        {
            var settings = CreateSettings();
            await using var schema = await TestSchema.CreateAsync(settings);
            using var services = CreateServices(settings);
            var store = services.GetRequiredService<IMetricsStore>();
            var definition = CreateDefinition();
            await store.RegisterDefinitionAsync(definition);

            var oldHour = CurrentUtcHour().AddHours(-27);
            var processed = CreateRecord("processed", "ORG1", definition.Key, oldHour.AddMinutes(20), "api-host", "success", "east", 1, false);
            var pending = CreateRecord("pending", "ORG1", definition.Key, oldHour.AddHours(1).AddMinutes(20), "api-host", "success", "east", 2, false);
            await InsertRawEventAsync(settings, processed);
            await InsertRawEventAsync(settings, pending);

            Assert.AreEqual(1, await store.ProcessHourlyRollupsAsync(oldHour.AddHours(1).UtcDateTime, 100));
            Assert.AreEqual(1, await store.PurgeRolledUpDetailsAsync(DateTime.UtcNow.AddHours(-24), 100));

            var status = await store.GetRollupStatusAsync(oldHour.AddHours(2).UtcDateTime);
            Assert.AreEqual(1L, status.PendingEventCount);

            var query = await QueryAsync(store, "ORG1", definition.Key, oldHour, oldHour.AddHours(1), null, new[] { "component" });
            Assert.AreEqual(1, query.Values.Single().Count);

            await store.RecordAsync(processed);
            var afterRetry = await QueryAsync(store, "ORG1", definition.Key, oldHour, oldHour.AddHours(1), null, new[] { "component" });
            Assert.AreEqual(1, afterRetry.Values.Single().Count);
        }

        [TestMethod]
        public async Task ExpiredEventDoesNotPreventFreshEventsInBatch()
        {
            var settings = CreateSettings();
            await using var schema = await TestSchema.CreateAsync(settings);
            using var services = CreateServices(settings);
            var store = services.GetRequiredService<IMetricsStore>();
            var definition = CreateDefinition();
            await store.RegisterDefinitionAsync(definition);

            var start = CurrentUtcHour();
            var expired = CreateRecord("expired", "ORG1", definition.Key, start.AddHours(-48), "api-host", "success", "east", 1, false);
            var fresh = CreateRecord("fresh", "ORG1", definition.Key, start, "api-host", "success", "east", 1, false);
            await store.RecordBatchAsync(new[] { expired, fresh });

            var old = await QueryAsync(store, "ORG1", definition.Key, start.AddHours(-48), start.AddHours(-47), null, new[] { "component" });
            Assert.AreEqual(0, old.Values.Count);
            var current = await QueryAsync(store, "ORG1", definition.Key, start, start.AddHours(1), null, new[] { "component" });
            Assert.AreEqual(1L, current.Values.Single().Count);
        }

        [TestMethod]
        public async Task InvalidBatch_IsAtomic_AndUndeclaredDimensionsAreRejected()
        {
            var settings = CreateSettings();
            await using var schema = await TestSchema.CreateAsync(settings);
            using var services = CreateServices(settings);
            var store = services.GetRequiredService<IMetricsStore>();
            var definition = CreateDefinition();
            await store.RegisterDefinitionAsync(definition);

            var start = CurrentUtcHour();
            var valid = CreateRecord("valid", "ORG1", definition.Key, start.AddMinutes(5), "api-host", "success", "east", 1, false);
            var invalid = new MetricRecord("invalid", "ORG1", definition.Key, start.AddMinutes(6),
                new Dictionary<string, object> { ["undeclared"] = "value" });

            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => store.RecordBatchAsync(new[] { valid, invalid }));
            var status = await store.GetRollupStatusAsync(start.AddHours(1).UtcDateTime);
            Assert.AreEqual(0L, status.PendingEventCount);
        }

        [TestMethod]
        public async Task TypedDefinitionsReconcileAndRecordThroughExistingCatalog()
        {
            var settings = CreateSettings();
            await using var schema = await TestSchema.CreateAsync(settings);
            var registrations = new ServiceCollection();
            registrations.AddSingleton<IMetricsStorageSettings>(settings);
            registrations.AddPostgresMetricsStore();
            registrations.AddMetric<TypedMetricTests.BuildCompletedMetric>();
            using var services = registrations.BuildServiceProvider();
            using var scope = services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IMetricsStore>();
            var metric = scope.ServiceProvider.GetRequiredService<TypedMetricTests.BuildCompletedMetric>();
            Assert.IsNull(await store.GetDefinitionAsync(metric.Definition.Key));

            await Task.WhenAll(services.ReconcileMetricDefinitionsAsync(), services.ReconcileMetricDefinitionsAsync());
            var definition = await store.GetDefinitionAsync(metric.Definition.Key);
            Assert.AreEqual(metric.Definition.Id, definition.Id);
            Assert.IsTrue(definition.IsReadOnly);
            Assert.AreEqual(4, definition.Dimensions.Count);
            Assert.AreEqual(1, (await store.ListDefinitionsAsync()).Count);
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
                store.RegisterDefinitionAsync(new MetricDefinition(definition.Key, "Runtime override")));
            Assert.IsFalse(await store.DeleteDefinitionAsync(definition.Key));

            var added = new MetricDimensionDefinition("region", "Region");
            var evolved = new MetricDefinition(definition.Key, definition.Name, dimensions: definition.Dimensions.Concat(new[] { added }),
                id: definition.Id, isReadOnly: true);
            await store.ReconcileDefinitionAsync(evolved);
            await services.ReconcileMetricDefinitionsAsync(); // Older API replica must not discard the added dimension.
            Assert.AreEqual(5, (await store.GetDefinitionAsync(definition.Key)).Dimensions.Count);
            var incompatible = new MetricDefinition(definition.Key, definition.Name, dimensions: new[]
            {
                new MetricDimensionDefinition("success", "Success", MetricDimensionValueType.String)
            }, id: definition.Id, isReadOnly: true);
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => store.ReconcileDefinitionAsync(incompatible));
            Assert.AreEqual(MetricDimensionValueType.Boolean,
                (await store.GetDefinitionAsync(definition.Key)).Dimensions.Single(d => d.Key == "success").ValueType);

            var start = CurrentUtcHour().AddHours(-1);
            var dimensions = new TypedMetricTests.BuildDimensions { Component = "api", Success = true, Duration = 2.75m };
            await metric.RecordAsync("typed-event", "ORG1", start.AddMinutes(1), dimensions, value: 3.25m);
            await metric.RecordAsync("typed-event", "ORG1", start.AddMinutes(1), dimensions, value: 3.25m);
            var raw = await QueryAsync(store, "ORG1", definition.Key, start, start.AddHours(1), null, new[] { "component" });
            Assert.AreEqual(1L, raw.Values.Single().Count);
            Assert.AreEqual(3.25m, raw.Values.Single().Value);
            Assert.AreEqual(1, await store.ProcessHourlyRollupsAsync(start.AddHours(1).UtcDateTime, 100));
            var rolledUp = await QueryAsync(store, "ORG1", definition.Key, start, start.AddHours(1), null, new[] { "component" });
            Assert.AreEqual(1L, rolledUp.Values.Single().Count);
            Assert.AreEqual(3.25m, rolledUp.Values.Single().Value);
        }

        [TestMethod]
        public async Task TypedReconciliationDoesNotOverwriteRuntimeDefinition()
        {
            var settings = CreateSettings();
            await using var schema = await TestSchema.CreateAsync(settings);
            using var services = CreateServices(settings);
            var store = services.GetRequiredService<IMetricsStore>();
            var metric = new TypedMetricTests.BuildCompletedMetric(store);
            var runtime = new MetricDefinition(metric.Definition.Key, "Runtime Definition", id: "runtime-id");
            await store.RegisterDefinitionAsync(runtime);
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => store.ReconcileDefinitionAsync(metric.Definition));
            var persisted = await store.GetDefinitionAsync(runtime.Key);
            Assert.AreEqual(runtime.Id, persisted.Id);
            Assert.AreEqual(runtime.Name, persisted.Name);
            Assert.IsFalse(persisted.IsReadOnly);
        }

        private static ServiceProvider CreateServices(TestMetricsStorageSettings settings)
        {
            var services = new ServiceCollection();
            services.AddSingleton<IMetricsStorageSettings>(settings);
            services.AddPostgresMetricsStore();
            return services.BuildServiceProvider();
        }

        private static MetricDefinition CreateDefinition() =>
            new MetricDefinition("build.completed", "Build Completed", "Completed build events", "Engineering", new[]
            {
                new MetricDimensionDefinition("component", "Component"),
                new MetricDimensionDefinition("buildTarget", "Build Target"),
                new MetricDimensionDefinition("result", "Result"),
                new MetricDimensionDefinition("region", "Region"),
                new MetricDimensionDefinition("attempt", "Attempt", MetricDimensionValueType.Number),
                new MetricDimensionDefinition("cached", "Cached", MetricDimensionValueType.Boolean),
                new MetricDimensionDefinition("executionId", "Execution", groupable: false)
            }, summary: "Completed builds", help: "Counts completed builds.", icon: "icon-build", categoryName: "Engineering", isReadOnly: true);

        private static MetricRecord CreateRecord(
            string eventId, string organizationId, string metric, DateTimeOffset timestamp,
            string component, string result, string region, int attempt, bool cached, decimal value = 1m) =>
            new MetricRecord(eventId, organizationId, metric, timestamp, new Dictionary<string, object>
            {
                ["component"] = component,
                ["buildTarget"] = "dotnet-app",
                ["result"] = result,
                ["region"] = region,
                ["attempt"] = attempt,
                ["cached"] = cached
            }, value);

        private static Task<MetricQueryResult> QueryAsync(
            IMetricsStore store, string organizationId, string metric, DateTimeOffset start, DateTimeOffset end,
            IEnumerable<MetricDimensionFilter> filters, IEnumerable<string> groupBy) =>
            store.QueryAsync(new MetricQuery(organizationId, metric, start, end, MetricBucket.Hour, filters, groupBy));

        private static void AssertDimensionCount(MetricQueryResult result, string component, long count)
        {
            var value = result.Values.Single(item =>
                item.Dimensions.TryGetValue("component", out var actual) &&
                String.Equals(actual as string, component, StringComparison.Ordinal));
            Assert.AreEqual(count, value.Count);
        }

        private static DateTimeOffset CurrentUtcHour()
        {
            var now = DateTimeOffset.UtcNow;
            return new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero);
        }

        private static async Task InsertRawEventAsync(TestMetricsStorageSettings settings, MetricRecord record)
        {
            var sql = $@"
INSERT INTO {QuoteIdentifier(settings.SchemaName)}.metrics (timestamp, event_id, organization_id, metric, dimensions)
VALUES (@timestamp, @event_id, @organization_id, @metric, @dimensions);";
            await using var connection = await OpenConnectionAsync(settings);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("timestamp", record.Timestamp);
            command.Parameters.AddWithValue("event_id", record.EventId);
            command.Parameters.AddWithValue("organization_id", record.OrganizationId);
            command.Parameters.AddWithValue("metric", record.Metric);
            command.Parameters.Add(new NpgsqlParameter("dimensions", NpgsqlTypes.NpgsqlDbType.Jsonb)
            {
                Value = Newtonsoft.Json.JsonConvert.SerializeObject(record.Dimensions)
            });
            await command.ExecuteNonQueryAsync();
        }

        private static TestMetricsStorageSettings CreateSettings() => new TestMetricsStorageSettings($"metrics_{Guid.NewGuid():N}");

        private static async Task<NpgsqlConnection> OpenConnectionAsync(TestMetricsStorageSettings settings)
        {
            var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder
            {
                Host = settings.HostName,
                Port = settings.Port,
                Database = settings.DatabaseName,
                Username = settings.UserName,
                Password = settings.Password
            }.ConnectionString);
            await connection.OpenAsync();
            return connection;
        }

        private sealed class TestSchema : IAsyncDisposable
        {
            private readonly TestMetricsStorageSettings _settings;
            private TestSchema(TestMetricsStorageSettings settings) => _settings = settings;

            public static async Task<TestSchema> CreateAsync(TestMetricsStorageSettings settings)
            {
                var schema = new TestSchema(settings);
                var quoted = QuoteIdentifier(settings.SchemaName);
                await using var connection = await OpenConnectionAsync(settings);
                var sql = $@"
CREATE EXTENSION IF NOT EXISTS timescaledb;
CREATE SCHEMA {quoted};
CREATE TABLE {quoted}.metrics_definition (
    id text NOT NULL UNIQUE,
    metric text PRIMARY KEY,
    name text NOT NULL,
    summary text NOT NULL DEFAULT '',
    help text NOT NULL DEFAULT '',
    icon text NOT NULL DEFAULT 'icon-pz-stock-1',
    description text NOT NULL DEFAULT '',
    category text,
    category_name text,
    is_read_only boolean NOT NULL DEFAULT false,
    dimensions jsonb NOT NULL DEFAULT '[]'::jsonb
);
CREATE TABLE {quoted}.metrics (
    timestamp timestamptz NOT NULL,
    event_id text NOT NULL,
    organization_id text NOT NULL,
    metric text NOT NULL,
    dimensions jsonb NOT NULL DEFAULT '{{}}'::jsonb,
    value numeric NOT NULL DEFAULT 1,
    rolled_up_at timestamptz,
    PRIMARY KEY (timestamp, event_id)
);
SELECT create_hypertable(format('%I.%I', @schema_name, 'metrics')::regclass, 'timestamp', if_not_exists => TRUE);
CREATE TABLE {quoted}.metrics_rollup (
    bucket_start timestamptz NOT NULL,
    organization_id text NOT NULL,
    metric text NOT NULL,
    dimensions jsonb NOT NULL DEFAULT '{{}}'::jsonb,
    count bigint NOT NULL DEFAULT 0 CHECK (count >= 0),
    value_sum numeric NOT NULL DEFAULT 0,
    PRIMARY KEY (bucket_start, organization_id, metric, dimensions)
);
SELECT create_hypertable(format('%I.%I', @schema_name, 'metrics_rollup')::regclass, 'bucket_start', if_not_exists => TRUE);";
                await using var command = new NpgsqlCommand(sql, connection);
                command.Parameters.AddWithValue("schema_name", settings.SchemaName);
                await command.ExecuteNonQueryAsync();
                return schema;
            }

            public async ValueTask DisposeAsync()
            {
                await using var connection = await OpenConnectionAsync(_settings);
                await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {QuoteIdentifier(_settings.SchemaName)} CASCADE;", connection);
                await command.ExecuteNonQueryAsync();
            }
        }

        private static string QuoteIdentifier(string value) => $"\"{value.Replace("\"", "\"\"")}\"";

        private sealed class TestMetricsStorageSettings : IMetricsStorageSettings
        {
            public TestMetricsStorageSettings(string schemaName) => SchemaName = schemaName;
            public string HostName => "127.0.0.1";
            public string UserName => "postgres";
            public string Password => String.Empty;
            public int Port => 19043;
            public string SchemaName { get; }
            public string DatabaseName => "postgres";
        }
    }
}
