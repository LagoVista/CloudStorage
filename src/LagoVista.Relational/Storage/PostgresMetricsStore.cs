using LagoVista;
using LagoVista.CloudStorage.Storage;
using LagoVista.CloudStorage.Storage.ConnectionSettings;
using Newtonsoft.Json;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.Relational.Storage
{
    [CriticalCoverage]
    public sealed class PostgresMetricsStore : IMetricsStore
    {
        private readonly IMetricsStorageSettings _settings;
        private readonly ILogger<PostgresMetricsStore> _logger;
        private readonly string _definitionsTable;
        private readonly string _eventsTable;
        private readonly string _rollupsTable;

        public PostgresMetricsStore(IMetricsStorageSettings settings, ILogger<PostgresMetricsStore> logger)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            if (String.IsNullOrWhiteSpace(settings.DatabaseName)) throw new ArgumentException("Metrics database name is required.", nameof(settings));
            if (String.IsNullOrWhiteSpace(settings.SchemaName)) throw new ArgumentException("Metrics schema name is required.", nameof(settings));

            var schema = QuoteIdentifier(settings.SchemaName);
            _definitionsTable = $"{schema}.{QuoteIdentifier("metrics_definition")}";
            _eventsTable = $"{schema}.{QuoteIdentifier("metrics")}";
            _rollupsTable = $"{schema}.{QuoteIdentifier("metrics_rollup")}";
        }

        public async Task RegisterDefinitionAsync(MetricDefinition definition, CancellationToken cancellationToken = default)
        {
            if (definition == null) throw new ArgumentNullException(nameof(definition));
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var affected = await WriteDefinitionAsync(connection, null, definition, false, false, cancellationToken).ConfigureAwait(false);
            if (affected == 0)
                throw new InvalidOperationException($"Metric '{definition.Key}' is owned by software and cannot be modified at runtime.");
        }

        public async Task ReconcileDefinitionAsync(MetricDefinition definition, CancellationToken cancellationToken = default)
        {
            if (definition == null) throw new ArgumentNullException(nameof(definition));
            if (!definition.IsReadOnly || definition.Id != MetricDefinitionIdentity.ForKey(definition.Key))
                throw new ArgumentException("A software-owned definition requires its deterministic ID and read-only flag.", nameof(definition));

            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            // The unique metric key serializes competing inserts; lock the existing row before comparing/updating it.
            var inserted = await WriteDefinitionAsync(connection, transaction, definition, true, true, cancellationToken).ConfigureAwait(false);
            if (inserted == 0)
            {
                MetricDefinition existing;
                await using (var command = new NpgsqlCommand($@"
SELECT id, metric, name, summary, help, icon, description, category, category_name, is_read_only, dimensions::text
FROM {_definitionsTable} WHERE metric = @metric FOR UPDATE;", connection, transaction))
                {
                    command.Parameters.AddWithValue("metric", definition.Key);
                    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        throw new InvalidOperationException($"Metric '{definition.Key}' changed during reconciliation.");
                    existing = ReadDefinition(reader);
                }

                if (!existing.IsReadOnly || existing.Id != definition.Id)
                    throw new InvalidOperationException($"Metric '{definition.Key}' already has a definition not owned by this software declaration.");

                var dimensions = existing.Dimensions.ToDictionary(d => d.Key, StringComparer.OrdinalIgnoreCase);
                foreach (var dimension in definition.Dimensions)
                {
                    if (dimensions.TryGetValue(dimension.Key, out var prior) &&
                        (prior.Key != dimension.Key || prior.ValueType != dimension.ValueType))
                        throw new InvalidOperationException($"Metric '{definition.Key}' has an incompatible dimension '{dimension.Key}'.");
                    dimensions[dimension.Key] = dimension;
                }
                // Retain dimensions absent from this binary, including during overlapping deployments.
                var merged = new MetricDefinition(definition.Key, definition.Name, definition.Description, definition.Category,
                    dimensions.Values.OrderBy(d => d.Key, StringComparer.Ordinal), existing.Id, definition.Summary,
                    definition.Help, definition.Icon, definition.CategoryName, true);
                if (!SameDefinition(existing, merged))
                    await WriteDefinitionAsync(connection, transaction, merged, false, true, cancellationToken).ConfigureAwait(false);
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        private static bool SameDefinition(MetricDefinition left, MetricDefinition right) =>
            left.Id == right.Id && left.Key == right.Key && left.Name == right.Name &&
            left.Summary == right.Summary && left.Help == right.Help && left.Icon == right.Icon &&
            left.Description == right.Description && left.Category == right.Category &&
            left.CategoryName == right.CategoryName && left.IsReadOnly == right.IsReadOnly &&
            left.Dimensions.Count == right.Dimensions.Count &&
            left.Dimensions.All(d => right.Dimensions.Any(r => r.Key == d.Key && r.Name == d.Name &&
                r.ValueType == d.ValueType && r.Filterable == d.Filterable && r.Groupable == d.Groupable));

        private async Task<int> WriteDefinitionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
            MetricDefinition definition, bool insertOnly, bool softwareOwned, CancellationToken cancellationToken)
        {
            var dimensionsJson = JsonConvert.SerializeObject(definition.Dimensions.Select(dimension => new StoredMetricDimension
            {
                Key = dimension.Key,
                Name = dimension.Name,
                ValueType = dimension.ValueType.ToString().ToLowerInvariant(),
                Filterable = dimension.Filterable,
                Groupable = dimension.Groupable
            }));

            var sql = $@"
INSERT INTO {_definitionsTable} AS existing
    (id, metric, name, summary, help, icon, description, category, category_name, is_read_only, dimensions)
VALUES
    (@id, @metric, @name, @summary, @help, @icon, @description, @category, @category_name, @is_read_only, @dimensions)
ON CONFLICT (metric) " + (insertOnly ? "DO NOTHING;" : @"
DO UPDATE SET
    id = EXCLUDED.id,
    name = EXCLUDED.name,
    summary = EXCLUDED.summary,
    help = EXCLUDED.help,
    icon = EXCLUDED.icon,
    description = EXCLUDED.description,
    category = EXCLUDED.category,
    category_name = EXCLUDED.category_name,
    is_read_only = EXCLUDED.is_read_only,
    dimensions = EXCLUDED.dimensions
WHERE @software_owned OR NOT (existing.is_read_only AND existing.id = @software_id);");

            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("id", definition.Id);
            command.Parameters.AddWithValue("metric", definition.Key);
            command.Parameters.AddWithValue("name", definition.Name);
            command.Parameters.AddWithValue("summary", definition.Summary);
            command.Parameters.AddWithValue("help", definition.Help);
            command.Parameters.AddWithValue("icon", definition.Icon);
            command.Parameters.AddWithValue("description", definition.Description);
            command.Parameters.AddWithValue("category", (object)definition.Category ?? DBNull.Value);
            command.Parameters.AddWithValue("category_name", (object)definition.CategoryName ?? DBNull.Value);
            command.Parameters.AddWithValue("is_read_only", definition.IsReadOnly);
            command.Parameters.Add(new NpgsqlParameter("dimensions", NpgsqlDbType.Jsonb) { Value = dimensionsJson });
            command.Parameters.AddWithValue("software_owned", softwareOwned);
            command.Parameters.AddWithValue("software_id", MetricDefinitionIdentity.ForKey(definition.Key));
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task<MetricDefinition> GetDefinitionAsync(string metric, CancellationToken cancellationToken = default)
        {
            if (String.IsNullOrWhiteSpace(metric)) throw new ArgumentNullException(nameof(metric));
            cancellationToken.ThrowIfCancellationRequested();

            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            return await GetDefinitionAsync(connection, metric, cancellationToken).ConfigureAwait(false);
        }


        public async Task<IReadOnlyList<MetricDefinition>> ListDefinitionsAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var definitions = new List<MetricDefinition>();
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var sql = $@"
SELECT id, metric, name, summary, help, icon, description, category, category_name, is_read_only, dimensions::text
FROM {_definitionsTable}
ORDER BY name, metric;";
            await using var command = new NpgsqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                definitions.Add(ReadDefinition(reader));
            return definitions.AsReadOnly();
        }

        public async Task<bool> DeleteDefinitionAsync(string metric, CancellationToken cancellationToken = default)
        {
            if (String.IsNullOrWhiteSpace(metric)) throw new ArgumentNullException(nameof(metric));
            cancellationToken.ThrowIfCancellationRequested();
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand($"DELETE FROM {_definitionsTable} WHERE metric = @metric AND NOT (is_read_only AND id = @software_id);", connection);
            command.Parameters.AddWithValue("metric", metric.Trim());
            command.Parameters.AddWithValue("software_id", MetricDefinitionIdentity.ForKey(metric));
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        }

        public async Task RecordAsync(MetricRecord record, CancellationToken cancellationToken = default)
        {
            if (record == null) throw new ArgumentNullException(nameof(record));
            cancellationToken.ThrowIfCancellationRequested();
            if (RejectExpiredEvent(record, DateTimeOffset.UtcNow)) return;

            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var definition = await RequireDefinitionAsync(connection, record.Metric, cancellationToken).ConfigureAwait(false);
            ValidateDimensions(definition, record.Dimensions, "record");
            await InsertEventAsync(connection, null, record, definition.Key, cancellationToken).ConfigureAwait(false);
        }

        public async Task RecordBatchAsync(IEnumerable<MetricRecord> records, CancellationToken cancellationToken = default)
        {
            if (records == null) throw new ArgumentNullException(nameof(records));
            cancellationToken.ThrowIfCancellationRequested();

            var materialized = records.ToList();
            if (materialized.Count == 0) return;
            if (materialized.Any(record => record == null))
                throw new ArgumentException("Metric batches cannot contain null records.", nameof(records));

            var receivedAt = DateTimeOffset.UtcNow;
            materialized = materialized.Where(record => !RejectExpiredEvent(record, receivedAt)).ToList();
            if (materialized.Count == 0) return;

            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var definitions = new Dictionary<string, MetricDefinition>(StringComparer.Ordinal);
            foreach (var record in materialized)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!definitions.TryGetValue(record.Metric, out var definition))
                {
                    definition = await RequireDefinitionAsync(connection, record.Metric, cancellationToken, transaction).ConfigureAwait(false);
                    definitions[record.Metric] = definition;
                }

                ValidateDimensions(definition, record.Dimensions, "record");
                await InsertEventAsync(connection, transaction, record, definition.Key, cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task<MetricQueryResult> QueryAsync(MetricQuery query, CancellationToken cancellationToken = default)
        {
            if (query == null) throw new ArgumentNullException(nameof(query));
            cancellationToken.ThrowIfCancellationRequested();

            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var definition = await RequireDefinitionAsync(connection, query.Metric, cancellationToken).ConfigureAwait(false);
            ValidateQueryDimensions(definition, query);

            var filterValues = query.Dimensions.ToDictionary(filter => filter.Key, filter => filter.Value, StringComparer.Ordinal);
            var filtersJson = JsonConvert.SerializeObject(filterValues);
            var bucketInterval = GetBucketInterval(query.Bucket);
            var select = new List<string> { $"time_bucket({bucketInterval}, bucket_start) AS report_bucket" };
            var groupBy = new List<string> { "report_bucket" };
            for (var index = 0; index < query.GroupByDimensions.Count; index++)
            {
                select.Add($"dimensions -> @group_key_{index} AS group_value_{index}");
                groupBy.Add($"group_value_{index}");
            }
            select.Add("SUM(count)::bigint AS count");
            select.Add("SUM(value_sum)::numeric AS value");

            var sql = $@"
WITH source_rows AS (
    SELECT bucket_start, organization_id, metric, dimensions, count, value_sum
    FROM {_rollupsTable}
    WHERE organization_id = @organization_id
      AND metric = @metric
      AND bucket_start >= @start
      AND bucket_start < @end
    UNION ALL
    SELECT time_bucket(INTERVAL '1 hour', timestamp) AS bucket_start,
           organization_id, metric, dimensions, COUNT(*)::bigint AS count, SUM(value)::numeric AS value_sum
    FROM {_eventsTable}
    WHERE organization_id = @organization_id
      AND metric = @metric
      AND rolled_up_at IS NULL
      AND timestamp >= @start
      AND timestamp < @end
    GROUP BY 1, 2, 3, 4
)
SELECT {String.Join(", ", select)}
FROM source_rows
WHERE dimensions @> @filters
GROUP BY {String.Join(", ", groupBy)}
ORDER BY {String.Join(", ", groupBy)};";

            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("organization_id", query.OrganizationId);
            command.Parameters.AddWithValue("metric", definition.Key);
            command.Parameters.AddWithValue("start", query.Start);
            command.Parameters.AddWithValue("end", query.End);
            command.Parameters.Add(new NpgsqlParameter("filters", NpgsqlDbType.Jsonb) { Value = filtersJson });
            for (var index = 0; index < query.GroupByDimensions.Count; index++)
                command.Parameters.AddWithValue($"group_key_{index}", query.GroupByDimensions[index]);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var values = new List<MetricValue>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var ordinal = 0;
                var timestamp = reader.GetFieldValue<DateTime>(ordinal++);
                var dimensions = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var groupKey in query.GroupByDimensions)
                {
                    dimensions[groupKey] = reader.IsDBNull(ordinal) ? null : ReadJsonScalar(reader.GetString(ordinal));
                    ordinal++;
                }

                var count = reader.GetInt64(ordinal++);
                var value = reader.GetDecimal(ordinal);
                values.Add(new MetricValue(new DateTimeOffset(DateTime.SpecifyKind(timestamp, DateTimeKind.Utc)), count, value, dimensions));
            }

            return new MetricQueryResult(values);
        }

        public async Task<int> ProcessHourlyRollupsAsync(DateTime completedThroughUtc, int batchSize = 1000, CancellationToken cancellationToken = default)
        {
            ValidateBatchSize(batchSize);
            var completedThrough = NormalizeUtc(completedThroughUtc);
            ValidateHourBoundary(completedThrough, nameof(completedThroughUtc));
            cancellationToken.ThrowIfCancellationRequested();

            var sql = $@"
WITH picked AS MATERIALIZED (
    SELECT timestamp, event_id, organization_id, metric, dimensions, value
    FROM {_eventsTable}
    WHERE rolled_up_at IS NULL
      AND timestamp < @completed_through
    ORDER BY timestamp, event_id
    LIMIT @batch_size
    FOR UPDATE SKIP LOCKED
),
aggregated AS (
    INSERT INTO {_rollupsTable} AS existing_rollup
        (bucket_start, organization_id, metric, dimensions, count, value_sum)
    SELECT time_bucket(INTERVAL '1 hour', timestamp),
           organization_id, metric, dimensions, COUNT(*)::bigint, SUM(value)::numeric
    FROM picked
    GROUP BY 1, 2, 3, 4
    ON CONFLICT (bucket_start, organization_id, metric, dimensions)
    DO UPDATE SET
        count = existing_rollup.count + EXCLUDED.count,
        value_sum = existing_rollup.value_sum + EXCLUDED.value_sum
    RETURNING 1
),
marked AS (
    UPDATE {_eventsTable} AS event
    SET rolled_up_at = @processed_at
    FROM picked
    WHERE event.timestamp = picked.timestamp
      AND event.event_id = picked.event_id
    RETURNING 1
)
SELECT COUNT(*)::bigint FROM marked;";

            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("completed_through", completedThrough);
            command.Parameters.AddWithValue("processed_at", DateTime.UtcNow);
            command.Parameters.AddWithValue("batch_size", batchSize);
            var processed = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return processed;
        }

        public async Task<int> PurgeRolledUpDetailsAsync(DateTime olderThanUtc, int batchSize = 5000, CancellationToken cancellationToken = default)
        {
            ValidateBatchSize(batchSize);
            var cutoff = NormalizeUtc(olderThanUtc);
            cancellationToken.ThrowIfCancellationRequested();

            var sql = $@"
WITH picked AS MATERIALIZED (
    SELECT timestamp, event_id
    FROM {_eventsTable}
    WHERE rolled_up_at IS NOT NULL
      AND timestamp < @cutoff
    ORDER BY timestamp, event_id
    LIMIT @batch_size
    FOR UPDATE SKIP LOCKED
),
deleted AS (
    DELETE FROM {_eventsTable} AS event
    USING picked
    WHERE event.timestamp = picked.timestamp
      AND event.event_id = picked.event_id
    RETURNING 1
)
SELECT COUNT(*)::bigint FROM deleted;";

            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("cutoff", cutoff);
            command.Parameters.AddWithValue("batch_size", batchSize);
            var deleted = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return deleted;
        }

        public async Task<MetricRollupStatus> GetRollupStatusAsync(DateTime completedThroughUtc, CancellationToken cancellationToken = default)
        {
            var completedThrough = NormalizeUtc(completedThroughUtc);
            ValidateHourBoundary(completedThrough, nameof(completedThroughUtc));
            cancellationToken.ThrowIfCancellationRequested();

            var sql = $@"
SELECT COUNT(*)::bigint, MIN(timestamp), MAX(timestamp)
FROM {_eventsTable}
WHERE rolled_up_at IS NULL
  AND timestamp < @completed_through;";

            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("completed_through", completedThrough);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                return new MetricRollupStatus(0, null, null);

            return new MetricRollupStatus(
                reader.GetInt64(0),
                reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1),
                reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2));
        }

        private async Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
        {
            var connection = new NpgsqlConnection(BuildConnectionString());
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }

        private async Task<MetricDefinition> RequireDefinitionAsync(
            NpgsqlConnection connection, string metric, CancellationToken cancellationToken, NpgsqlTransaction transaction = null)
        {
            var definition = await GetDefinitionAsync(connection, metric, cancellationToken, transaction).ConfigureAwait(false);
            if (definition == null) throw new InvalidOperationException($"Metric definition '{metric}' has not been registered.");
            return definition;
        }

        private async Task<MetricDefinition> GetDefinitionAsync(
            NpgsqlConnection connection, string metric, CancellationToken cancellationToken, NpgsqlTransaction transaction = null)
        {
            var sql = $@"
SELECT id, metric, name, summary, help, icon, description, category, category_name, is_read_only, dimensions::text
FROM {_definitionsTable}
WHERE metric = @metric OR id = @metric
LIMIT 1;";
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("metric", metric.Trim());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
            return ReadDefinition(reader);
        }

        private static MetricDefinition ReadDefinition(NpgsqlDataReader reader)
        {
            var storedDimensions = JsonConvert.DeserializeObject<List<StoredMetricDimension>>(reader.GetString(10))
                ?? new List<StoredMetricDimension>();
            var dimensions = storedDimensions.Select(dimension => new MetricDimensionDefinition(
                dimension.Key,
                dimension.Name,
                ParseValueType(dimension.ValueType),
                dimension.Filterable,
                dimension.Groupable));
            return new MetricDefinition(
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                dimensions,
                id: reader.GetString(0),
                summary: reader.GetString(3),
                help: reader.GetString(4),
                icon: reader.GetString(5),
                categoryName: reader.IsDBNull(8) ? null : reader.GetString(8),
                isReadOnly: reader.GetBoolean(9));
        }

        private bool RejectExpiredEvent(MetricRecord record, DateTimeOffset receivedAt)
        {
            var age = receivedAt - record.Timestamp;
            if (age <= TimeSpan.FromHours(24)) return false;

            _logger.LogWarning(new EventId(2401, "MetricEventExpired"),
                "Rejected metric event older than 24 hours. Metric={MetricKey} OrganizationId={OrganizationId} EventId={MetricEventId} EventTimestamp={EventTimestamp} AgeHours={AgeHours}",
                record.Metric, record.OrganizationId, record.EventId, record.Timestamp, age.TotalHours);
            return true;
        }

        private async Task InsertEventAsync(
            NpgsqlConnection connection, NpgsqlTransaction transaction, MetricRecord record, string metricKey, CancellationToken cancellationToken)
        {
            var dimensionsJson = SerializeDimensions(record.Dimensions);

            var sql = $@"
INSERT INTO {_eventsTable} (timestamp, event_id, organization_id, metric, dimensions, value)
VALUES (@timestamp, @event_id, @organization_id, @metric, @dimensions, @value)
ON CONFLICT (timestamp, event_id) DO NOTHING;";

            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("timestamp", record.Timestamp);
            command.Parameters.AddWithValue("event_id", record.EventId);
            command.Parameters.AddWithValue("organization_id", record.OrganizationId);
            command.Parameters.AddWithValue("metric", metricKey);
            command.Parameters.Add(new NpgsqlParameter("dimensions", NpgsqlDbType.Jsonb) { Value = dimensionsJson });
            command.Parameters.AddWithValue("value", record.Value);
            var inserted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (inserted == 1) return;

            if (!await VerifyExistingEventAsync(connection, transaction, record, metricKey, dimensionsJson, cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("Metric event idempotency conflict could not be resolved.");
        }

        private async Task<bool> VerifyExistingEventAsync(
            NpgsqlConnection connection, NpgsqlTransaction transaction, MetricRecord record, string metricKey,
            string dimensionsJson, CancellationToken cancellationToken)
        {
            var verifySql = $@"
SELECT organization_id, metric, dimensions = @dimensions, value = @value
FROM {_eventsTable}
WHERE timestamp = @timestamp AND event_id = @event_id;";
            await using var verify = new NpgsqlCommand(verifySql, connection, transaction);
            verify.Parameters.AddWithValue("timestamp", record.Timestamp);
            verify.Parameters.AddWithValue("event_id", record.EventId);
            verify.Parameters.Add(new NpgsqlParameter("dimensions", NpgsqlDbType.Jsonb) { Value = dimensionsJson });
            verify.Parameters.AddWithValue("value", record.Value);
            await using var reader = await verify.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return false;
            if (reader.GetString(0) != record.OrganizationId || reader.GetString(1) != metricKey ||
                !reader.GetBoolean(2) || !reader.GetBoolean(3))
                throw new InvalidOperationException($"Metric event '{record.EventId}' was previously recorded with different content.");
            return true;
        }

        private static void ValidateDimensions(MetricDefinition definition, IReadOnlyDictionary<string, object> values, string usage)
        {
            var allowed = definition.Dimensions.ToDictionary(dimension => dimension.Key, StringComparer.Ordinal);
            foreach (var pair in values)
            {
                if (!allowed.TryGetValue(pair.Key, out var dimension))
                    throw new InvalidOperationException($"Metric '{definition.Key}' {usage} contains undeclared dimension '{pair.Key}'.");
                ValidateDimensionValue(dimension, pair.Value, usage);
            }
        }

        private static void ValidateQueryDimensions(MetricDefinition definition, MetricQuery query)
        {
            var allowed = definition.Dimensions.ToDictionary(dimension => dimension.Key, StringComparer.Ordinal);
            foreach (var filter in query.Dimensions)
            {
                if (!allowed.TryGetValue(filter.Key, out var dimension) || !dimension.Filterable)
                    throw new InvalidOperationException($"Metric '{definition.Key}' cannot be filtered by dimension '{filter.Key}'.");
                ValidateDimensionValue(dimension, filter.Value, "query filter");
            }
            foreach (var key in query.GroupByDimensions)
            {
                if (!allowed.TryGetValue(key, out var dimension) || !dimension.Groupable)
                    throw new InvalidOperationException($"Metric '{definition.Key}' cannot be grouped by dimension '{key}'.");
            }
        }

        private static void ValidateDimensionValue(MetricDimensionDefinition dimension, object value, string usage)
        {
            var valid = dimension.ValueType switch
            {
                MetricDimensionValueType.String => value is string,
                MetricDimensionValueType.Boolean => value is bool,
                MetricDimensionValueType.Number => IsNumber(value),
                _ => false
            };
            if (!valid)
                throw new InvalidOperationException($"Metric dimension '{dimension.Key}' expects {dimension.ValueType} values for {usage}.");
            if (value is double doubleValue && (Double.IsNaN(doubleValue) || Double.IsInfinity(doubleValue)))
                throw new InvalidOperationException($"Metric dimension '{dimension.Key}' cannot contain a non-finite number.");
            if (value is float floatValue && (Single.IsNaN(floatValue) || Single.IsInfinity(floatValue)))
                throw new InvalidOperationException($"Metric dimension '{dimension.Key}' cannot contain a non-finite number.");
        }

        private static bool IsNumber(object value) =>
            value is byte || value is sbyte || value is short || value is ushort ||
            value is int || value is uint || value is long || value is ulong ||
            value is float || value is double || value is decimal;

        private static string SerializeDimensions(IReadOnlyDictionary<string, object> dimensions)
        {
            var ordered = new SortedDictionary<string, object>(StringComparer.Ordinal);
            foreach (var dimension in dimensions) ordered.Add(dimension.Key, dimension.Value);
            return JsonConvert.SerializeObject(ordered);
        }

        private static object ReadJsonScalar(string json)
        {
            using var textReader = new StringReader(json);
            using var reader = new JsonTextReader(textReader) { DateParseHandling = DateParseHandling.None };
            if (!reader.Read()) throw new InvalidOperationException("Stored metric dimension is empty.");
            return reader.TokenType switch
            {
                JsonToken.String => reader.Value,
                JsonToken.Integer => reader.Value,
                JsonToken.Float => reader.Value,
                JsonToken.Boolean => reader.Value,
                JsonToken.Null => null,
                _ => throw new InvalidOperationException("Metric dimensions must remain flat JSON scalar values.")
            };
        }

        private static MetricDimensionValueType ParseValueType(string valueType)
        {
            if (Enum.TryParse(valueType, true, out MetricDimensionValueType parsed) &&
                Enum.IsDefined(typeof(MetricDimensionValueType), parsed))
                return parsed;
            throw new InvalidOperationException($"Unknown metric dimension value type '{valueType}'.");
        }

        private static string GetBucketInterval(MetricBucket bucket) => bucket switch
        {
            MetricBucket.Hour => "INTERVAL '1 hour'",
            MetricBucket.Day => "INTERVAL '1 day'",
            MetricBucket.Week => "INTERVAL '1 week'",
            MetricBucket.Month => "INTERVAL '1 month'",
            _ => throw new ArgumentOutOfRangeException(nameof(bucket))
        };

        private static DateTime NormalizeUtc(DateTime value)
        {
            if (value.Kind == DateTimeKind.Utc) return value;
            if (value.Kind == DateTimeKind.Local) return value.ToUniversalTime();
            return DateTime.SpecifyKind(value, DateTimeKind.Utc);
        }

        private static void ValidateHourBoundary(DateTime value, string parameterName)
        {
            if (value.Ticks % TimeSpan.TicksPerHour != 0)
                throw new ArgumentException("Rollup processing and retention boundaries must align to UTC hours.", parameterName);
        }

        private static void ValidateBatchSize(int batchSize)
        {
            if (batchSize < 1 || batchSize > 50000) throw new ArgumentOutOfRangeException(nameof(batchSize), "Batch size must be between 1 and 50000.");
        }

        private string BuildConnectionString()
        {
            return new NpgsqlConnectionStringBuilder
            {
                Host = _settings.HostName,
                Port = _settings.Port,
                Database = _settings.DatabaseName,
                Username = _settings.UserName,
                Password = _settings.Password,
                Timeout = 10,
                CommandTimeout = 30,
                Pooling = true
            }.ConnectionString;
        }

        private static string QuoteIdentifier(string identifier)
        {
            if (String.IsNullOrWhiteSpace(identifier)) throw new ArgumentNullException(nameof(identifier));
            return $"\"{identifier.Replace("\"", "\"\"")}\"";
        }

        private sealed class StoredMetricDimension
        {
            public string Key { get; set; }
            public string Name { get; set; }
            public string ValueType { get; set; }
            public bool Filterable { get; set; }
            public bool Groupable { get; set; }
        }
    }
}
