using Cassandra;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.CloudStorage.Storage.StorageProviders.Cassandra
{
    /// <summary>
    /// Cassandra LWT implementation of conditional operational storage.
    /// The normal operational store owns schema creation/reconciliation and reads;
    /// this class adds atomic IF NOT EXISTS / IF version = ? mutations.
    /// </summary>
    public sealed class CassandraConditionalOperationalDataStore<TRecord> : IConditionalOperationalDataStore<TRecord>
        where TRecord : class, IConditionalOperationalDataRecord, new()
    {
        private readonly ILogger<CassandraConditionalOperationalDataStore<TRecord>> _logger;
        private readonly CassandraOperationalRecordMap<TRecord> _map;
        private readonly CassandraOperationalDataStore<TRecord> _baseStore;
        private PreparedStatement _create;
        private PreparedStatement _replace;
        private PreparedStatement _delete;

        public CassandraConditionalOperationalDataStore(
            ICassandraSessionFactory sessionFactory,
            OperationalDataStoreOptions<TRecord> options,
            ILogger<CassandraConditionalOperationalDataStore<TRecord>> logger = null)
        {
            if (sessionFactory == null) throw new ArgumentNullException(nameof(sessionFactory));
            _logger = logger ?? NullLogger<CassandraConditionalOperationalDataStore<TRecord>>.Instance;
            _map = new CassandraOperationalRecordMap<TRecord>(options ?? throw new ArgumentNullException(nameof(options)));
            _baseStore = new CassandraOperationalDataStore<TRecord>(sessionFactory, options);
        }

        public Task<TRecord> GetAsync(
            string organizationId,
            string id,
            CancellationToken cancellationToken = default)
        {
            return _baseStore.GetAsync(organizationId, id, cancellationToken);
        }

        public Task<StoragePageResult<TRecord>> QueryAsync(
            StorageQuery<TRecord> query,
            CancellationToken cancellationToken = default)
        {
            return _baseStore.QueryAsync(query, cancellationToken);
        }

        public async Task<ConditionalMutationResult<TRecord>> TryCreateAsync(
            TRecord record,
            CancellationToken cancellationToken = default)
        {
            if (record == null) throw new ArgumentNullException(nameof(record));
            ValidateIdentity(record.OrganizationId, record.Id);
            cancellationToken.ThrowIfCancellationRequested();

            StampForCreate(record);

            // Ensure schema readiness without fetching and discarding a record.
            var session = await _baseStore.GetReadySessionAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var prepared = await GetCreateAsync(session).ConfigureAwait(false);
            var rows = await ExecuteMutationAsync(session, prepared.Bind(_map.Values(record)), "create", record.OrganizationId, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (WasApplied(rows))
                return new ConditionalMutationResult<TRecord>(true, record);

            var current = await _baseStore.GetAsync(record.OrganizationId, record.Id, cancellationToken).ConfigureAwait(false);
            return new ConditionalMutationResult<TRecord>(false, current);
        }

        public async Task<ConditionalMutationResult<TRecord>> TryReplaceAsync(
            TRecord record,
            long expectedVersion,
            CancellationToken cancellationToken = default)
        {
            if (record == null) throw new ArgumentNullException(nameof(record));
            ValidateIdentity(record.OrganizationId, record.Id);
            ValidateExpectedVersion(expectedVersion);
            cancellationToken.ThrowIfCancellationRequested();

            var session = await _baseStore.GetReadySessionAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            record.LastUpdatedDate = DateTime.UtcNow;
            record.Version = checked(expectedVersion + 1);

            var prepared = await GetReplaceAsync(session).ConfigureAwait(false);
            var values = BuildReplaceValues(record, expectedVersion);
            var rows = await ExecuteMutationAsync(session, prepared.Bind(values), "replace", record.OrganizationId, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (WasApplied(rows))
                return new ConditionalMutationResult<TRecord>(true, record);

            var current = await _baseStore.GetAsync(record.OrganizationId, record.Id, cancellationToken).ConfigureAwait(false);
            return new ConditionalMutationResult<TRecord>(false, current);
        }

        public async Task<ConditionalMutationResult<TRecord>> TryDeleteAsync(
            string organizationId,
            string id,
            long expectedVersion,
            CancellationToken cancellationToken = default)
        {
            ValidateIdentity(organizationId, id);
            ValidateExpectedVersion(expectedVersion);
            cancellationToken.ThrowIfCancellationRequested();

            var session = await _baseStore.GetReadySessionAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var prepared = await GetDeleteAsync(session).ConfigureAwait(false);
            var values = BuildIdentityValues(organizationId, id)
                .Concat(new object[] { expectedVersion })
                .ToArray();

            var rows = await ExecuteMutationAsync(session, prepared.Bind(values), "delete", organizationId, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (WasApplied(rows))
                return new ConditionalMutationResult<TRecord>(true, null);

            var current = await _baseStore.GetAsync(organizationId, id, cancellationToken).ConfigureAwait(false);
            return new ConditionalMutationResult<TRecord>(false, current);
        }

        private async Task<RowSet> ExecuteMutationAsync(ISession session, BoundStatement statement,
            string operation, string organizationId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var started = Stopwatch.GetTimestamp();
            try
            {
                return await session.ExecuteAsync(statement).ConfigureAwait(false);
            }
            catch (WriteTimeoutException ex)
            {
                // A timeout does not prove that the conditional mutation was not applied.
                // Keep the original exception and never turn it into a normal CAS rejection.
                using (var sha = SHA256.Create())
                {
                    var fingerprint = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(organizationId))).Replace("-", String.Empty).Substring(0, 16);
                    var elapsed = (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency;
                    _logger.LogWarning("Cassandra conditional {Operation} timed out on {Table}; partition {PartitionFingerprint}, consistency {Consistency}, write type {WriteType}, received {Received}, required {Required}, elapsed {ElapsedMs} ms; outcome unknown.",
                        operation, _map.TableName, fingerprint, ex.ConsistencyLevel, ex.WriteType,
                        ex.ReceivedAcknowledgements, ex.RequiredAcknowledgements, elapsed);
                }
                throw;
            }
        }

        private async Task<PreparedStatement> GetCreateAsync(ISession session)
        {
            if (_create != null) return _create;

            var columns = _map.Properties.Select(property => property.CqlIdentifier).ToList();
            var markers = String.Join(", ", columns.Select(_ => "?"));
            _create = await session.PrepareAsync(
                $"INSERT INTO {_map.CqlTableName} ({String.Join(", ", columns)}) VALUES ({markers}) IF NOT EXISTS")
                .ConfigureAwait(false);
            return _create;
        }

        private async Task<PreparedStatement> GetReplaceAsync(ISession session)
        {
            if (_replace != null) return _replace;

            var mutable = MutableProperties();
            var assignments = String.Join(", ", mutable.Select(property => $"{property.CqlIdentifier} = ?"));
            var partition = _map.PartitionProperties[0];

            _replace = await session.PrepareAsync(
                $"UPDATE {_map.CqlTableName} SET {assignments} WHERE {partition.CqlIdentifier} = ? AND {_map.Key.CqlIdentifier} = ? IF {CassandraCqlIdentifier.Quote(nameof(IConditionalOperationalDataRecord.Version))} = ?")
                .ConfigureAwait(false);
            return _replace;
        }

        private async Task<PreparedStatement> GetDeleteAsync(ISession session)
        {
            if (_delete != null) return _delete;

            var partition = _map.PartitionProperties[0];
            _delete = await session.PrepareAsync(
                $"DELETE FROM {_map.CqlTableName} WHERE {partition.CqlIdentifier} = ? AND {_map.Key.CqlIdentifier} = ? IF {CassandraCqlIdentifier.Quote(nameof(IConditionalOperationalDataRecord.Version))} = ?")
                .ConfigureAwait(false);
            return _delete;
        }

        private object[] BuildReplaceValues(TRecord record, long expectedVersion)
        {
            var values = new List<object>();
            foreach (var property in MutableProperties())
            {
                values.Add(_map.DriverValue(property, property.Property.GetValue(record)));
            }

            values.AddRange(BuildIdentityValues(record.OrganizationId, record.Id));
            values.Add(expectedVersion);
            return values.ToArray();
        }

        private IReadOnlyList<CassandraRecordProperty> MutableProperties()
        {
            var partitionNames = new HashSet<string>(
                _map.PartitionProperties.Select(property => property.Property.Name),
                StringComparer.OrdinalIgnoreCase);

            return _map.Properties
                .Where(property =>
                    !partitionNames.Contains(property.Property.Name) &&
                    !String.Equals(property.Property.Name, _map.Key.Property.Name, StringComparison.OrdinalIgnoreCase))
                .ToList()
                .AsReadOnly();
        }

        private object[] BuildIdentityValues(string organizationId, string id)
        {
            return new[]
            {
                _map.DriverValue(_map.PartitionProperties[0], organizationId),
                _map.DriverValue(_map.Key, id)
            };
        }

        private static bool WasApplied(RowSet rows)
        {
            var row = rows?.FirstOrDefault();
            return row != null && row.GetValue<bool>("[applied]");
        }

        private static void StampForCreate(TRecord record)
        {
            var now = DateTime.UtcNow;

            if (record.CreationDate == default)
                record.CreationDate = now;
            else if (record.CreationDate.Kind == DateTimeKind.Local)
                record.CreationDate = record.CreationDate.ToUniversalTime();
            else if (record.CreationDate.Kind == DateTimeKind.Unspecified)
                record.CreationDate = DateTime.SpecifyKind(record.CreationDate, DateTimeKind.Utc);

            record.LastUpdatedDate = now;
            record.Version = 1;
        }

        private static void ValidateExpectedVersion(long expectedVersion)
        {
            if (expectedVersion <= 0)
                throw new ArgumentOutOfRangeException(nameof(expectedVersion), "Expected version must be greater than zero.");
        }

        private static void ValidateIdentity(string organizationId, string id)
        {
            if (String.IsNullOrWhiteSpace(organizationId)) throw new ArgumentNullException(nameof(organizationId));
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentNullException(nameof(id));
        }
    }
}
