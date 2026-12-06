using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace LagoVista.CloudStorage.Storage
{
    public enum MetricDimensionValueType
    {
        String,
        Number,
        Boolean
    }

    public enum MetricBucket
    {
        Hour,
        Day,
        Week,
        Month
    }

    public sealed class MetricDimensionDefinition
    {
        public MetricDimensionDefinition(
            string key,
            string name,
            MetricDimensionValueType valueType = MetricDimensionValueType.String,
            bool filterable = true,
            bool groupable = true)
        {
            ValidateDimensionKey(key);
            if (String.IsNullOrWhiteSpace(name)) throw new ArgumentNullException(nameof(name));
            if (!Enum.IsDefined(typeof(MetricDimensionValueType), valueType)) throw new ArgumentOutOfRangeException(nameof(valueType));

            Key = key.Trim();
            Name = name.Trim();
            ValueType = valueType;
            Filterable = filterable;
            Groupable = groupable;
        }

        public string Key { get; }
        public string Name { get; }
        public MetricDimensionValueType ValueType { get; }
        public bool Filterable { get; }
        public bool Groupable { get; }

        internal static void ValidateDimensionKey(string key)
        {
            if (String.IsNullOrWhiteSpace(key)) throw new ArgumentNullException(nameof(key));
            if (!String.Equals(key, key.Trim(), StringComparison.Ordinal)) throw new ArgumentException("Dimension keys cannot contain leading or trailing whitespace.", nameof(key));
            key = key.Trim();
            if (key.Length > 64 || key[0] < 'a' || key[0] > 'z' ||
                key.Any(character =>
                    !((character >= 'a' && character <= 'z') ||
                      (character >= 'A' && character <= 'Z') ||
                      (character >= '0' && character <= '9') ||
                      character == '_')))
                throw new ArgumentException("Dimension keys must be lower-camel or snake-case identifiers beginning with a lowercase letter.", nameof(key));
        }
    }

    public sealed class MetricDefinition
    {
        public MetricDefinition(
            string key,
            string name,
            string description = "",
            string category = null,
            IEnumerable<MetricDimensionDefinition> dimensions = null,
            string id = null,
            string summary = null,
            string help = null,
            string icon = null,
            string categoryName = null,
            bool isReadOnly = false)
        {
            if (String.IsNullOrWhiteSpace(key)) throw new ArgumentNullException(nameof(key));
            if (String.IsNullOrWhiteSpace(name)) throw new ArgumentNullException(nameof(name));

            Key = key.Trim();
            Id = String.IsNullOrWhiteSpace(id) ? Key : id.Trim();
            Name = name.Trim();
            Description = description ?? String.Empty;
            Summary = String.IsNullOrWhiteSpace(summary) ? Name : summary.Trim();
            Help = help ?? String.Empty;
            Icon = String.IsNullOrWhiteSpace(icon) ? "icon-pz-stock-1" : icon.Trim();
            Category = String.IsNullOrWhiteSpace(category) ? null : category.Trim();
            CategoryName = String.IsNullOrWhiteSpace(categoryName) ? Category : categoryName.Trim();
            IsReadOnly = isReadOnly;

            var items = (dimensions ?? Array.Empty<MetricDimensionDefinition>()).ToList();
            if (items.Any(item => item == null)) throw new ArgumentException("Metric dimensions cannot contain null entries.", nameof(dimensions));
            if (items.GroupBy(item => item.Key, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
                throw new ArgumentException("Metric dimension keys must be unique.", nameof(dimensions));

            Dimensions = items.AsReadOnly();
        }

        public string Id { get; }
        public string Key { get; }
        public string Name { get; }
        public string Description { get; }
        public string Summary { get; }
        public string Help { get; }
        public string Icon { get; }
        public string Category { get; }
        public string CategoryName { get; }
        public bool IsReadOnly { get; }
        public IReadOnlyList<MetricDimensionDefinition> Dimensions { get; }
    }

    /// <summary>One metric observation. Producers must reuse EventId and Timestamp when retrying; omitted values represent one occurrence.</summary>
    public sealed class MetricRecord
    {
        public MetricRecord(
            string eventId,
            string organizationId,
            string metric,
            DateTimeOffset timestamp,
            IReadOnlyDictionary<string, object> dimensions = null,
            decimal value = 1m)
        {
            if (String.IsNullOrWhiteSpace(eventId)) throw new ArgumentNullException(nameof(eventId));
            if (String.IsNullOrWhiteSpace(organizationId)) throw new ArgumentNullException(nameof(organizationId));
            if (String.IsNullOrWhiteSpace(metric)) throw new ArgumentNullException(nameof(metric));

            EventId = eventId.Trim();
            OrganizationId = organizationId.Trim();
            Metric = metric.Trim();
            Timestamp = timestamp.ToUniversalTime();
            Value = value;

            var values = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var dimension in dimensions ?? new Dictionary<string, object>())
            {
                var key = dimension.Key?.Trim();
                MetricDimensionDefinition.ValidateDimensionKey(key);
                if (dimension.Value == null) throw new ArgumentException($"Dimension '{key}' cannot be null.", nameof(dimensions));
                values.Add(key, dimension.Value);
            }
            Dimensions = new ReadOnlyDictionary<string, object>(values);
        }

        public string EventId { get; }
        public string OrganizationId { get; }
        public string Metric { get; }
        public DateTimeOffset Timestamp { get; }
        public decimal Value { get; }
        public IReadOnlyDictionary<string, object> Dimensions { get; }
    }

    public sealed class MetricDimensionFilter
    {
        public MetricDimensionFilter(string key, object value)
        {
            MetricDimensionDefinition.ValidateDimensionKey(key);
            if (value == null) throw new ArgumentNullException(nameof(value));

            Key = key.Trim();
            Value = value;
        }

        public string Key { get; }
        public object Value { get; }
    }

    public sealed class MetricQuery
    {
        public MetricQuery(
            string organizationId,
            string metric,
            DateTimeOffset start,
            DateTimeOffset end,
            MetricBucket bucket = MetricBucket.Hour,
            IEnumerable<MetricDimensionFilter> dimensions = null,
            IEnumerable<string> groupByDimensions = null)
        {
            if (String.IsNullOrWhiteSpace(organizationId)) throw new ArgumentNullException(nameof(organizationId));
            if (String.IsNullOrWhiteSpace(metric)) throw new ArgumentNullException(nameof(metric));
            if (!Enum.IsDefined(typeof(MetricBucket), bucket)) throw new ArgumentOutOfRangeException(nameof(bucket));

            OrganizationId = organizationId.Trim();
            Metric = metric.Trim();
            Start = start.ToUniversalTime();
            End = end.ToUniversalTime();
            if (Start >= End) throw new ArgumentException("Metric query start must be before end.");
            if (!IsHourBoundary(Start) || !IsHourBoundary(End))
                throw new ArgumentException("Metric query ranges must align to UTC hour boundaries so persisted hourly counts remain exact.");

            Bucket = bucket;
            Dimensions = (dimensions ?? Array.Empty<MetricDimensionFilter>()).ToList().AsReadOnly();
            if (Dimensions.GroupBy(filter => filter.Key, StringComparer.Ordinal).Any(group => group.Count() > 1))
                throw new ArgumentException("Metric query dimension filters must have unique keys.", nameof(dimensions));

            var groupKeys = (groupByDimensions ?? Array.Empty<string>()).ToList();
            foreach (var key in groupKeys) MetricDimensionDefinition.ValidateDimensionKey(key);
            if (groupKeys.Distinct(StringComparer.Ordinal).Count() != groupKeys.Count)
                throw new ArgumentException("Metric group-by dimensions must be unique.", nameof(groupByDimensions));
            GroupByDimensions = groupKeys.AsReadOnly();
        }

        public string OrganizationId { get; }
        public string Metric { get; }
        public DateTimeOffset Start { get; }
        public DateTimeOffset End { get; }
        public MetricBucket Bucket { get; }
        public IReadOnlyList<MetricDimensionFilter> Dimensions { get; }
        public IReadOnlyList<string> GroupByDimensions { get; }

        private static bool IsHourBoundary(DateTimeOffset value) =>
            value.UtcDateTime.Ticks % TimeSpan.TicksPerHour == 0;
    }

    public sealed class MetricValue
    {
        public MetricValue(DateTimeOffset timestamp, long count, IReadOnlyDictionary<string, object> dimensions = null)
            : this(timestamp, count, count, dimensions)
        {
        }

        public MetricValue(DateTimeOffset timestamp, long count, decimal value, IReadOnlyDictionary<string, object> dimensions = null)
        {
            Timestamp = timestamp.ToUniversalTime();
            Count = count;
            Value = value;
            Dimensions = dimensions ?? new ReadOnlyDictionary<string, object>(new Dictionary<string, object>());
        }

        public DateTimeOffset Timestamp { get; }
        public long Count { get; }
        public decimal Value { get; }
        public IReadOnlyDictionary<string, object> Dimensions { get; }
    }

    public sealed class MetricQueryResult
    {
        public MetricQueryResult(IEnumerable<MetricValue> values)
        {
            Values = (values ?? Array.Empty<MetricValue>()).ToList().AsReadOnly();
        }

        public IReadOnlyList<MetricValue> Values { get; }
    }

    public sealed class MetricRollupStatus
    {
        public MetricRollupStatus(long pendingEventCount, DateTimeOffset? oldestPendingEventUtc, DateTimeOffset? newestPendingEventUtc)
        {
            PendingEventCount = pendingEventCount;
            OldestPendingEventUtc = oldestPendingEventUtc?.ToUniversalTime();
            NewestPendingEventUtc = newestPendingEventUtc?.ToUniversalTime();
        }

        public long PendingEventCount { get; }
        public DateTimeOffset? OldestPendingEventUtc { get; }
        public DateTimeOffset? NewestPendingEventUtc { get; }
    }
}
