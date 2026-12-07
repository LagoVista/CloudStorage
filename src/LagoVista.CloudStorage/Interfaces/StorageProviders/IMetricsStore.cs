using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.CloudStorage.Storage
{
    public interface IMetricsStore
    {
        Task RegisterDefinitionAsync(MetricDefinition definition, CancellationToken cancellationToken = default);
        /// <summary>Idempotently synchronizes a software-owned definition without overwriting runtime-owned definitions.</summary>
        Task ReconcileDefinitionAsync(MetricDefinition definition, CancellationToken cancellationToken = default);
        Task<MetricDefinition> GetDefinitionAsync(string metric, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<MetricDefinition>> ListDefinitionsAsync(CancellationToken cancellationToken = default);
        Task<bool> DeleteDefinitionAsync(string metric, CancellationToken cancellationToken = default);
        /// <summary>Records an event. Events older than 24 hours are rejected with a warning and are not retried.</summary>
        Task RecordAsync(MetricRecord record, CancellationToken cancellationToken = default);
        /// <summary>Rejects expired events individually with warnings; remaining eligible events are recorded atomically.</summary>
        Task RecordBatchAsync(IEnumerable<MetricRecord> records, CancellationToken cancellationToken = default);
        Task<MetricQueryResult> QueryAsync(MetricQuery query, CancellationToken cancellationToken = default);

        /// <summary>Atomically increments hourly rollups and marks the selected raw events in the same transaction.</summary>
        Task<int> ProcessHourlyRollupsAsync(DateTime completedThroughUtc, int batchSize = 1000, CancellationToken cancellationToken = default);

        /// <summary>Deletes only already-rolled-up raw events older than the retention cutoff.</summary>
        Task<int> PurgeRolledUpDetailsAsync(DateTime olderThanUtc, int batchSize = 5000, CancellationToken cancellationToken = default);

        /// <summary>Reports the unprocessed backlog for completed UTC hours.</summary>
        Task<MetricRollupStatus> GetRollupStatusAsync(DateTime completedThroughUtc, CancellationToken cancellationToken = default);
    }
}
