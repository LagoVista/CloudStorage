using LagoVista.Core.Interfaces;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.CloudStorage.Storage
{
    /// <summary>Opt-in immutable insert for activity records with a stable complete primary key.</summary>
    public interface IConditionalActivityRecordStore<TRecord> where TRecord : IActivityRecord
    {
        Task<ConditionalActivityInsertResult<TRecord>> TryInsertAsync(TRecord record, CancellationToken cancellationToken = default, TimeSpan? maximumLifetime = null);
        Task<StoragePageResult<TRecord>> QueryAsync(HistoryQuery<TRecord> query, CancellationToken cancellationToken = default);
    }

    public sealed class ConditionalActivityInsertResult<TRecord> where TRecord : IActivityRecord
    {
        public ConditionalActivityInsertResult(bool applied, TRecord current)
        {
            Applied = applied;
            Current = current;
        }

        public bool Applied { get; }
        /// <summary>The accepted row, including the original payload on a duplicate.</summary>
        public TRecord Current { get; }
    }
}
