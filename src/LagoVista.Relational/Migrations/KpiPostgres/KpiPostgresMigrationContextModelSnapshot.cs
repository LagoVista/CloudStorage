using System;
// Frozen initial KPI PostgreSQL model. Keep this independent of the mutable context.
using LagoVista.Relational.DataContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace LagoVista.Relational.Migrations.KpiPostgres;

[DbContext(typeof(KpiPostgresMigrationContext))]
public sealed class KpiPostgresMigrationContextModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("App:ProviderName", "Npgsql.EntityFrameworkCore.PostgreSQL")
            .HasAnnotation("ProductVersion", "9.0.13")
            .HasAnnotation("Relational:MaxIdentifierLength", 63);
        modelBuilder.UseIdentityByDefaultColumns();

        modelBuilder.Entity("LagoVista.Relational.DataContexts.KpiMetricDefinitionEntity", entity =>
        {
            entity.Property<string>("Id").HasColumnName("id").HasColumnType("text").IsRequired();
            entity.Property<string>("Metric").HasColumnName("metric").HasColumnType("text").IsRequired();
            entity.Property<string>("Name").HasColumnName("name").HasColumnType("text").IsRequired();
            entity.Property<string>("Summary").HasColumnName("summary").HasColumnType("text").HasDefaultValue("").IsRequired();
            entity.Property<string>("Help").HasColumnName("help").HasColumnType("text").HasDefaultValue("").IsRequired();
            entity.Property<string>("Icon").HasColumnName("icon").HasColumnType("text").HasDefaultValue("icon-pz-stock-1").IsRequired();
            entity.Property<string>("Description").HasColumnName("description").HasColumnType("text").HasDefaultValue("").IsRequired();
            entity.Property<string>("Category").HasColumnName("category").HasColumnType("text");
            entity.Property<string>("CategoryName").HasColumnName("category_name").HasColumnType("text");
            entity.Property<bool>("IsReadOnly").HasColumnName("is_read_only").HasColumnType("boolean").HasDefaultValue(false);
            entity.Property<string>("DimensionsJson").HasColumnName("dimensions").HasColumnType("jsonb").HasDefaultValueSql("'[]'::jsonb").IsRequired();
            entity.HasKey("Metric").HasName("pk_metrics_definition");
            entity.HasIndex("Id").IsUnique().HasDatabaseName("ux_metrics_definition_id");
            entity.HasIndex("Category").HasDatabaseName("ix_metrics_definition_category");
            entity.ToTable("metrics_definition", "public");
        });

        modelBuilder.Entity("LagoVista.Relational.DataContexts.KpiMetricEventEntity", entity =>
        {
            entity.Property<DateTimeOffset>("Timestamp").HasColumnName("timestamp").HasColumnType("timestamp with time zone").IsRequired();
            entity.Property<string>("EventId").HasColumnName("event_id").HasColumnType("text").IsRequired();
            entity.Property<string>("OrganizationId").HasColumnName("organization_id").HasColumnType("text").IsRequired();
            entity.Property<string>("Metric").HasColumnName("metric").HasColumnType("text").IsRequired();
            entity.Property<decimal>("Value").HasColumnName("value").HasColumnType("numeric").HasDefaultValue(1m).IsRequired();
            entity.Property<string>("DimensionsJson").HasColumnName("dimensions").HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb").IsRequired();
            entity.Property<DateTimeOffset?>("RolledUpAt").HasColumnName("rolled_up_at").HasColumnType("timestamp with time zone");
            entity.HasKey("Timestamp", "EventId").HasName("pk_metrics");
            entity.HasIndex("OrganizationId", "Metric", "Timestamp").HasDatabaseName("ix_metrics_org_metric_timestamp");
            entity.HasIndex("Timestamp").HasDatabaseName("ix_metrics_unrolled_timestamp").HasFilter("\"rolled_up_at\" IS NULL");
            entity.HasIndex("DimensionsJson").HasDatabaseName("ix_metrics_dimensions").HasMethod("gin");
            entity.ToTable("metrics", "public");
        });

        modelBuilder.Entity("LagoVista.Relational.DataContexts.KpiMetricRollupEntity", entity =>
        {
            entity.Property<DateTimeOffset>("BucketStart").HasColumnName("bucket_start").HasColumnType("timestamp with time zone").IsRequired();
            entity.Property<string>("OrganizationId").HasColumnName("organization_id").HasColumnType("text").IsRequired();
            entity.Property<string>("Metric").HasColumnName("metric").HasColumnType("text").IsRequired();
            entity.Property<string>("DimensionsJson").HasColumnName("dimensions").HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb").IsRequired();
            entity.Property<long>("Count").HasColumnName("count").HasColumnType("bigint").HasDefaultValue(0L).IsRequired();
            entity.Property<decimal>("ValueSum").HasColumnName("value_sum").HasColumnType("numeric").HasDefaultValue(0m).IsRequired();
            entity.HasKey("BucketStart", "OrganizationId", "Metric", "DimensionsJson").HasName("pk_metrics_rollup");
            entity.HasIndex("OrganizationId", "Metric", "BucketStart").HasDatabaseName("ix_metrics_rollup_org_metric_bucket");
            entity.HasIndex("DimensionsJson").HasDatabaseName("ix_metrics_rollup_dimensions").HasMethod("gin");
            entity.ToTable("metrics_rollup", "public", table =>
            {
                table.HasCheckConstraint("ck_metrics_rollup_count_nonnegative", "\"count\" >= 0");
            });
        });
    }
}
