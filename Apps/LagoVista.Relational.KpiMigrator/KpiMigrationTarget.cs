using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;

namespace LagoVista.Relational.KpiMigration;

internal sealed class KpiMigrationTarget
{
    public string Id { get; set; } = "";
    public string Database { get; set; } = "";
    public string ConfigurationTargetKey { get; set; } = "";
    private sealed class Catalog
    {
        public Job[] Jobs { get; set; } = Array.Empty<Job>();
    }
    private sealed class Job
    {
        public string Id { get; set; } = "";
        public KpiMigrationTarget[] LogicalTargets { get; set; } = Array.Empty<KpiMigrationTarget>();
    }
    private static KpiMigrationTarget[] ReadTargets()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("database-jobs.json")
            ?? throw new InvalidOperationException("Embedded database job catalog is required.");
        using var reader = new StreamReader(stream);
        var catalog = JsonConvert.DeserializeObject<Catalog>(reader.ReadToEnd())
            ?? throw new InvalidOperationException("Invalid database job catalog.");
        return catalog.Jobs.SingleOrDefault(job => job.Id == "kpi-schema-migrator")?.LogicalTargets
            ?? Array.Empty<KpiMigrationTarget>();
    }
    public static KpiMigrationTarget Resolve(string key)
    {
        var target = ReadTargets().SingleOrDefault(item => item.ConfigurationTargetKey == key);
        if (target is null || !System.Text.RegularExpressions.Regex.IsMatch(target.Database, @"\A[a-z][a-z0-9_]{0,62}\z"))
            throw new InvalidOperationException("MIGRATION_TARGET is not an approved KPI database target.");
        return target;
    }
    public static bool IsAuthorizedDatabase(string database) => ReadTargets().Any(target => target.Database == database);
}
