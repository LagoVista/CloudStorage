using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LagoVista.CloudStorage.Storage
{
    /// <summary>Declares the persisted key and reporting metadata of a typed dimension.</summary>
    [AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
    public sealed class MetricDimensionAttribute : Attribute
    {
        public MetricDimensionAttribute(string key, string name)
        {
            Key = key;
            Name = name;
        }

        public string Key { get; }
        public string Name { get; }
        public bool Filterable { get; set; } = true;
        public bool Groupable { get; set; } = true;
        public bool Optional { get; set; }
    }

    public interface IMetricDeclaration
    {
        MetricDefinition Definition { get; }
    }

    /// <summary>A single declaration supplies both the persisted definition and typed event recording.</summary>
    public abstract class Metric<TDimensions> : IMetricDeclaration
    {
        private readonly IMetricsStore _store;

        protected Metric(IMetricsStore store, string key, string name, string description = "",
            string category = null, string summary = null, string help = null, string icon = null,
            string categoryName = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            if (String.IsNullOrWhiteSpace(key)) throw new ArgumentNullException(nameof(key));
            // A stable normalized ID is compatible with the existing definition management API.
            Definition = new MetricDefinition(key, name, description, category,
                TypedMetricDimensions<TDimensions>.Definitions, id: StableDefinitionId(key.Trim()),
                summary: summary, help: help, icon: icon, categoryName: categoryName, isReadOnly: true);
        }

        public MetricDefinition Definition { get; }

        public Task RecordAsync(string eventId, string organizationId, DateTimeOffset timestamp,
            TDimensions dimensions, decimal value = 1m, CancellationToken cancellationToken = default)
        {
            var record = new MetricRecord(eventId, organizationId, Definition.Key, timestamp,
                TypedMetricDimensions<TDimensions>.Read(dimensions), value);
            return _store.RecordAsync(record, cancellationToken);
        }

        private static string StableDefinitionId(string key)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes("metric-definition:" + key)), 0, 16)
                    .Replace("-", String.Empty);
        }
    }

    internal static class TypedMetricDimensions<TDimensions>
    {
        private sealed class Binding
        {
            public MetricDimensionDefinition Definition { get; set; }
            public Func<TDimensions, object> Read { get; set; }
            public bool Optional { get; set; }
        }

        private static readonly Binding[] Bindings = CreateBindings();
        internal static readonly IReadOnlyList<MetricDimensionDefinition> Definitions =
            Array.AsReadOnly(Bindings.Select(binding => binding.Definition).ToArray());

        internal static IReadOnlyDictionary<string, object> Read(TDimensions dimensions)
        {
            if ((object)dimensions == null) throw new ArgumentNullException(nameof(dimensions));
            var result = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var binding in Bindings)
            {
                var value = binding.Read(dimensions);
                if (value != null)
                    result.Add(binding.Definition.Key, value);
                else if (!binding.Optional)
                    throw new ArgumentException($"Metric dimension '{binding.Definition.Key}' is required.", nameof(dimensions));
            }
            return result;
        }

        private static Binding[] CreateBindings()
        {
            var bindings = new List<Binding>();
            foreach (var property in typeof(TDimensions).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                var attribute = property.GetCustomAttribute<MetricDimensionAttribute>();
                if (attribute == null) continue;
                if (property.GetMethod == null || !property.GetMethod.IsPublic || property.GetIndexParameters().Length != 0)
                    throw new InvalidOperationException($"Metric dimension '{property.Name}' must be a readable non-indexed property.");

                var underlying = Nullable.GetUnderlyingType(property.PropertyType);
                var type = underlying ?? property.PropertyType;
                var parameter = Expression.Parameter(typeof(TDimensions), "dimensions");
                var read = Expression.Lambda<Func<TDimensions, object>>(
                    Expression.Convert(Expression.Property(parameter, property), typeof(object)), parameter).Compile();
                bindings.Add(new Binding
                {
                    Definition = new MetricDimensionDefinition(attribute.Key, attribute.Name,
                        ValueType(type), attribute.Filterable, attribute.Groupable),
                    Read = read,
                    Optional = attribute.Optional || underlying != null
                });
            }

            return bindings.OrderBy(binding => binding.Definition.Key, StringComparer.Ordinal).ToArray();
        }

        private static MetricDimensionValueType ValueType(Type type)
        {
            if (type == typeof(string)) return MetricDimensionValueType.String;
            if (type == typeof(bool)) return MetricDimensionValueType.Boolean;
            if (type == typeof(byte) || type == typeof(sbyte) || type == typeof(short) || type == typeof(ushort) ||
                type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong) ||
                type == typeof(float) || type == typeof(double) || type == typeof(decimal))
                return MetricDimensionValueType.Number;
            throw new InvalidOperationException($"Unsupported metric dimension type '{type.FullName}'.");
        }
    }

    public static class TypedMetricServiceCollectionExtensions
    {
        /// <summary>Registers a typed metric and its discoverable declaration; performs no database I/O.</summary>
        public static IServiceCollection AddMetric<TMetric>(this IServiceCollection services)
            where TMetric : class, IMetricDeclaration
        {
            if (services == null) throw new ArgumentNullException(nameof(services));
            services.TryAddScoped<TMetric>();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IMetricDeclaration, MetricRegistration<TMetric>>());
            return services;
        }

        private sealed class MetricRegistration<TMetric> : IMetricDeclaration where TMetric : class, IMetricDeclaration
        {
            private readonly TMetric _metric;
            public MetricRegistration(TMetric metric) => _metric = metric;
            public MetricDefinition Definition => _metric.Definition;
        }
    }
}
