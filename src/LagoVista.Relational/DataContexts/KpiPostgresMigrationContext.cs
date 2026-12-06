using System;
using Microsoft.EntityFrameworkCore;

namespace LagoVista.Relational.DataContexts;

/// <summary>
/// Fresh PostgreSQL KPI schema. This context owns only the three KPI tables:
/// metric definitions, raw events, and hourly rollups.
/// </summary>
public sealed class KpiPostgresMigrationContext(DbContextOptions<KpiPostgresMigrationContext> options) : DbContext(options)
{
    public DbSet<KpiMetricDefinitionEntity> MetricDefinitions => Set<KpiMetricDefinitionEntity>();
    public DbSet<KpiMetricEventEntity> Metrics => Set<KpiMetricEventEntity>();
    public DbSet<KpiMetricRollupEntity> MetricsRollups => Set<KpiMetricRollupEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("App:ProviderName", "Npgsql.EntityFrameworkCore.PostgreSQL");

        modelBuilder.Entity<KpiMetricDefinitionEntity>(entity =>
        {
            entity.ToTable("metrics_definition", "public");
            entity.HasKey(record => record.Metric).HasName("pk_metrics_definition");
            entity.Property(record => record.Id).HasColumnName("id").HasColumnType("text").IsRequired();
            entity.HasIndex(record => record.Id).IsUnique().HasDatabaseName("ux_metrics_definition_id");
            entity.Property(record => record.Metric).HasColumnName("metric").HasColumnType("text").IsRequired();
            entity.Property(record => record.Name).HasColumnName("name").HasColumnType("text").IsRequired();
            entity.Property(record => record.Summary).HasColumnName("summary").HasColumnType("text").HasDefaultValue("").IsRequired();
            entity.Property(record => record.Help).HasColumnName("help").HasColumnType("text").HasDefaultValue("").IsRequired();
            entity.Property(record => record.Icon).HasColumnName("icon").HasColumnType("text").HasDefaultValue("icon-pz-stock-1").IsRequired();
            entity.Property(record => record.CategoryName).HasColumnName("category_name").HasColumnType("text");
            entity.Property(record => record.IsReadOnly).HasColumnName("is_read_only").HasColumnType("boolean").HasDefaultValue(false).IsRequired();
            entity.Property(record => record.Description).HasColumnName("description").HasColumnType("text").HasDefaultValue("").IsRequired();
            entity.Property(record => record.Category).HasColumnName("category").HasColumnType("text");
            entity.Property(record => record.DimensionsJson).HasColumnName("dimensions").HasColumnType("jsonb").HasDefaultValueSql("'[]'::jsonb").IsRequired();
            entity.HasIndex(record => record.Category).HasDatabaseName("ix_metrics_definition_category");
        });

        modelBuilder.Entity<KpiMetricEventEntity>(entity =>
        {
            entity.ToTable("metrics", "public");
            entity.HasKey(record => new { record.Timestamp, record.EventId }).HasName("pk_metrics");
            entity.Property(record => record.Timestamp).HasColumnName("timestamp").HasColumnType("timestamp with time zone").IsRequired();
            entity.Property(record => record.EventId).HasColumnName("event_id").HasColumnType("text").IsRequired();
            entity.Property(record => record.OrganizationId).HasColumnName("organization_id").HasColumnType("text").IsRequired();
            entity.Property(record => record.Metric).HasColumnName("metric").HasColumnType("text").IsRequired();
            entity.Property(record => record.Value).HasColumnName("value").HasColumnType("numeric").HasDefaultValue(1m).IsRequired();
            entity.Property(record => record.DimensionsJson).HasColumnName("dimensions").HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb").IsRequired();
            entity.Property(record => record.RolledUpAt).HasColumnName("rolled_up_at").HasColumnType("timestamp with time zone");
            entity.HasIndex(record => new { record.OrganizationId, record.Metric, record.Timestamp })
                .HasDatabaseName("ix_metrics_org_metric_timestamp");
            entity.HasIndex(record => record.Timestamp)
                .HasDatabaseName("ix_metrics_unrolled_timestamp")
                .HasFilter("\"rolled_up_at\" IS NULL");
            entity.HasIndex(record => record.DimensionsJson)
                .HasDatabaseName("ix_metrics_dimensions")
                .HasMethod("gin");
        });

        modelBuilder.Entity<KpiMetricRollupEntity>(entity =>
        {
            entity.ToTable("metrics_rollup", "public", table =>
                table.HasCheckConstraint("ck_metrics_rollup_count_nonnegative", "\"count\" >= 0"));
            entity.HasKey(record => new { record.BucketStart, record.OrganizationId, record.Metric, record.DimensionsJson })
                .HasName("pk_metrics_rollup");
            entity.Property(record => record.BucketStart).HasColumnName("bucket_start").HasColumnType("timestamp with time zone").IsRequired();
            entity.Property(record => record.OrganizationId).HasColumnName("organization_id").HasColumnType("text").IsRequired();
            entity.Property(record => record.Metric).HasColumnName("metric").HasColumnType("text").IsRequired();
            entity.Property(record => record.DimensionsJson).HasColumnName("dimensions").HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb").IsRequired();
            entity.Property(record => record.Count).HasColumnName("count").HasColumnType("bigint").HasDefaultValue(0L).IsRequired();
            entity.Property(record => record.ValueSum).HasColumnName("value_sum").HasColumnType("numeric").HasDefaultValue(0m).IsRequired();
            entity.HasIndex(record => new { record.OrganizationId, record.Metric, record.BucketStart })
                .HasDatabaseName("ix_metrics_rollup_org_metric_bucket");
            entity.HasIndex(record => record.DimensionsJson)
                .HasDatabaseName("ix_metrics_rollup_dimensions")
                .HasMethod("gin");
        });
    }
}

/// <summary>Reporting metadata for a metric and its supported dimensions.</summary>
public sealed class KpiMetricDefinitionEntity
{
    public string Id { get; set; } = string.Empty;
    public string Metric { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string Help { get; set; } = string.Empty;
    public string Icon { get; set; } = "icon-pz-stock-1";
    public string Description { get; set; } = string.Empty;
    public string Category { get; set; }
    public string CategoryName { get; set; }
    public bool IsReadOnly { get; set; }
    /// <summary>JSON array describing dimension keys, labels, scalar types, and reporting capabilities.</summary>
    public string DimensionsJson { get; set; } = "[]";
}

/// <summary>One occurrence. The event identity is unique within its immutable UTC timestamp.</summary>
public sealed class KpiMetricEventEntity
{
    public DateTimeOffset Timestamp { get; set; }
    public string EventId { get; set; } = string.Empty;
    public string OrganizationId { get; set; } = string.Empty;
    public string Metric { get; set; } = string.Empty;
    public string DimensionsJson { get; set; } = "{}";
    public decimal Value { get; set; } = 1m;
    public DateTimeOffset? RolledUpAt { get; set; }
}

/// <summary>One hourly count for an exact organization, metric, and complete dimensions object.</summary>
public sealed class KpiMetricRollupEntity
{
    public DateTimeOffset BucketStart { get; set; }
    public string OrganizationId { get; set; } = string.Empty;
    public string Metric { get; set; } = string.Empty;
    public string DimensionsJson { get; set; } = "{}";
    public long Count { get; set; }
    public decimal ValueSum { get; set; }
}
