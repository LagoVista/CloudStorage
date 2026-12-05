using System.Linq;
using LagoVista.Relational.DataContexts;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace Relational.Tests;

public sealed class KpiMigrationModelTests
{
    [Test]
    public void ModelMatchesFrozenMigrationAndLegacyRepositoryColumns()
    {
        using var context = new KpiPostgresMigrationContextDesignTimeFactory().CreateDbContext(System.Array.Empty<string>());
        Assert.That(context.Database.GetMigrations().Single(), Is.EqualTo("20261205150000_InitialKpiPostgres"));
        Assert.That(context.Database.HasPendingModelChanges(), Is.False);
        var metrics = context.Model.FindEntityType(typeof(MetricsDTO))!;
        Assert.That(metrics.FindPrimaryKey(), Is.Null);
        Assert.That(metrics.FindProperty(nameof(MetricsDTO.MetricName))!.GetColumnName(), Is.EqualTo("metric"));
        Assert.That(metrics.FindProperty(nameof(MetricsDTO.OrgName))!.GetColumnName(), Is.EqualTo("org"));
        Assert.That(metrics.FindProperty(nameof(MetricsDTO.CategoryName))!.GetColumnName(), Is.EqualTo("category"));
    }
}
