using System;
using System.Linq;
using LagoVista.Relational.DataContexts;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace Relational.Tests;

public sealed class KpiMigrationModelTests
{
    [Test]
    public void ModelMatchesFrozenMigrationAndDefinesOnlyTheThreeKpiTables()
    {
        using var context = new KpiPostgresMigrationContextDesignTimeFactory().CreateDbContext(Array.Empty<string>());

        Assert.That(context.Database.GetMigrations().ToArray(), Is.EqualTo(new[]
        {
            "20261205150000_InitialKpiPostgres",
            "20261206203800_AddMetricValues"
        }));
        Assert.That(context.Database.HasPendingModelChanges(), Is.False);
        Assert.That(context.Model.GetEntityTypes().Count(), Is.EqualTo(3));

        var definitions = context.Model.FindEntityType(typeof(KpiMetricDefinitionEntity))!;
        Assert.That(definitions.GetTableName(), Is.EqualTo("metrics_definition"));
        Assert.That(definitions.FindPrimaryKey()!.Properties.Select(property => property.GetColumnName()).ToArray(),
            Is.EqualTo(new[] { "metric" }));
        Assert.That(definitions.FindProperty(nameof(KpiMetricDefinitionEntity.DimensionsJson))!.GetColumnType(), Is.EqualTo("jsonb"));

        var metrics = context.Model.FindEntityType(typeof(KpiMetricEventEntity))!;
        Assert.That(metrics.GetTableName(), Is.EqualTo("metrics"));
        Assert.That(metrics.FindPrimaryKey()!.Properties.Select(property => property.GetColumnName()).ToArray(),
            Is.EqualTo(new[] { "timestamp", "event_id" }));
        Assert.That(metrics.FindProperty(nameof(KpiMetricEventEntity.DimensionsJson))!.GetColumnType(), Is.EqualTo("jsonb"));
        Assert.That(metrics.FindProperty(nameof(KpiMetricEventEntity.Value))!.GetColumnName(), Is.EqualTo("value"));
        Assert.That(metrics.FindProperty(nameof(KpiMetricEventEntity.Value))!.GetColumnType(), Is.EqualTo("numeric"));
        Assert.That(metrics.FindProperty(nameof(KpiMetricEventEntity.Value))!.GetDefaultValue(), Is.EqualTo(1m));
        Assert.That(metrics.FindProperty(nameof(KpiMetricEventEntity.RolledUpAt))!.GetColumnName(), Is.EqualTo("rolled_up_at"));
        Assert.That(metrics.FindProperty("Span"), Is.Null);

        var rollups = context.Model.FindEntityType(typeof(KpiMetricRollupEntity))!;
        Assert.That(rollups.GetTableName(), Is.EqualTo("metrics_rollup"));
        Assert.That(rollups.FindPrimaryKey()!.Properties.Select(property => property.GetColumnName()).ToArray(),
            Is.EqualTo(new[] { "bucket_start", "organization_id", "metric", "dimensions" }));
        Assert.That(rollups.FindProperty(nameof(KpiMetricRollupEntity.Count))!.GetColumnType(), Is.EqualTo("bigint"));
        Assert.That(rollups.FindProperty(nameof(KpiMetricRollupEntity.ValueSum))!.GetColumnName(), Is.EqualTo("value_sum"));
        Assert.That(rollups.FindProperty(nameof(KpiMetricRollupEntity.ValueSum))!.GetColumnType(), Is.EqualTo("numeric"));
        Assert.That(rollups.FindProperty(nameof(KpiMetricRollupEntity.ValueSum))!.GetDefaultValue(), Is.EqualTo(0m));
        Assert.That(rollups.FindProperty(nameof(KpiMetricRollupEntity.DimensionsJson))!.GetColumnType(), Is.EqualTo("jsonb"));
    }
}
