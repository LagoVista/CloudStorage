using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace LagoVista.CloudStorage.Storage
{
    /// <summary>Explicit one-time startup reconciliation. Hosts opt in; DI registration itself performs no I/O.</summary>
    public static class MetricDefinitionReconciler
    {
        public static async Task ReconcileMetricDefinitionsAsync(this IServiceProvider services,
            CancellationToken cancellationToken = default)
        {
            if (services == null) throw new ArgumentNullException(nameof(services));
            using (var scope = services.CreateScope())
            {
                var definitions = scope.ServiceProvider.GetServices<IMetricDeclaration>()
                    .Select(declaration => declaration.Definition)
                    .OrderBy(definition => definition.Key, StringComparer.Ordinal)
                    .ToArray();
                var duplicate = definitions.GroupBy(definition => definition.Key, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault(group => group.Count() > 1);
                if (duplicate != null)
                    throw new InvalidOperationException($"Multiple software declarations use metric key '{duplicate.Key}'.");
                if (definitions.Length == 0) return;

                var store = scope.ServiceProvider.GetRequiredService<IMetricsStore>();
                foreach (var definition in definitions)
                    await store.ReconcileDefinitionAsync(definition, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
