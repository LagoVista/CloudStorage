# Software-defined metrics

The shared metrics store supports both database-managed runtime definitions and software-defined metrics. They use the same definition catalog, event storage, hourly rollups and reporting queries.

## Define and register

Declare a metric in the owning module, deriving from `Metric<TDimensions>`. Annotate dimensions with explicit stable keys and reporting labels. Supported types are string, boolean and numeric scalars. Nullable value types and dimensions marked Optional may be omitted; a required null dimension is rejected. A dimensionless metric uses an empty dimensions class.

```csharp
public sealed class BuildDimensions
{
    [MetricDimension("component", "Component")]
    public string Component { get; set; }

    [MetricDimension("success", "Success")]
    public bool Success { get; set; }
}

public sealed class BuildCompletedMetric : Metric<BuildDimensions>
{
    public BuildCompletedMetric(IMetricsStore store)
        : base(store, "build-completed", "Build Completed", category: "engineering") { }
}

// Module DI registration:
services.AddMetric<BuildCompletedMetric>();
```

Registration makes the typed recorder and its definition discoverable; it does not perform database I/O. Inject the typed metric and record a measurement:

```csharp
await metric.RecordAsync(eventId, organizationId, timestamp,
    new BuildDimensions { Component = componentKey, Success = true });
```

The optional decimal value defaults to 1m. Reuse event ID and timestamp on retries.

## Reconcile at startup

API Host is the designated reconciliation host. Its one-time startup hook calls `IServiceProvider.ReconcileMetricDefinitionsAsync` before producers start. Other hosts may register and resolve typed metrics but must not automatically reconcile. Ensure the API composition includes all module declarations before a producer in another host is deployed.

The store inserts missing definitions, preserves identity, updates compatible descriptive metadata, merges additive dimensions, and retains dimensions from newer overlapping deployments. Runtime-defined key collisions and incompatible dimension types are reported explicitly rather than silently overwritten. Software-owned rows have deterministic IDs and are read-only. Repeated registration is a no-op for unchanged definitions. This is catalog data reconciliation, not schema migration.

No other storage, reporting path or per-metric DDL is required.
