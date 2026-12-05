using LagoVista.Relational.DataContexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LagoVista.Relational.Migrations.KpiPostgres;

[DbContext(typeof(KpiPostgresMigrationContext))]
[Migration("20261205150000_InitialKpiPostgres")]
public sealed class InitialKpiPostgres : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE EXTENSION IF NOT EXISTS timescaledb;

            CREATE TABLE public.metrics_definition (
                id text NOT NULL,
                metric text NOT NULL,
                name text NOT NULL,
                summary text NOT NULL DEFAULT '',
                help text NOT NULL DEFAULT '',
                icon text NOT NULL DEFAULT 'icon-pz-stock-1',
                description text NOT NULL DEFAULT '',
                category text NULL,
                category_name text NULL,
                is_read_only boolean NOT NULL DEFAULT false,
                dimensions jsonb NOT NULL DEFAULT '[]'::jsonb,
                CONSTRAINT pk_metrics_definition PRIMARY KEY (metric),
                CONSTRAINT ux_metrics_definition_id UNIQUE (id)
            );
            CREATE INDEX ix_metrics_definition_category
                ON public.metrics_definition (category);

            CREATE TABLE public.metrics (
                timestamp timestamp with time zone NOT NULL,
                event_id text NOT NULL,
                organization_id text NOT NULL,
                metric text NOT NULL,
                dimensions jsonb NOT NULL DEFAULT '{}'::jsonb,
                rolled_up_at timestamp with time zone NULL,
                CONSTRAINT pk_metrics PRIMARY KEY (timestamp, event_id)
            );
            SELECT create_hypertable('public.metrics', 'timestamp', if_not_exists => TRUE);
            CREATE INDEX ix_metrics_org_metric_timestamp
                ON public.metrics (organization_id, metric, timestamp);
            CREATE INDEX ix_metrics_unrolled_timestamp
                ON public.metrics (timestamp)
                WHERE rolled_up_at IS NULL;
            CREATE INDEX ix_metrics_dimensions
                ON public.metrics USING GIN (dimensions);

            CREATE TABLE public.metrics_rollup (
                bucket_start timestamp with time zone NOT NULL,
                organization_id text NOT NULL,
                metric text NOT NULL,
                dimensions jsonb NOT NULL DEFAULT '{}'::jsonb,
                count bigint NOT NULL DEFAULT 0,
                CONSTRAINT pk_metrics_rollup
                    PRIMARY KEY (bucket_start, organization_id, metric, dimensions),
                CONSTRAINT ck_metrics_rollup_count_nonnegative CHECK (count >= 0)
            );
            SELECT create_hypertable('public.metrics_rollup', 'bucket_start', if_not_exists => TRUE);
            CREATE INDEX ix_metrics_rollup_org_metric_bucket
                ON public.metrics_rollup (organization_id, metric, bucket_start);
            CREATE INDEX ix_metrics_rollup_dimensions
                ON public.metrics_rollup USING GIN (dimensions);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TABLE IF EXISTS public.metrics_rollup;
            DROP TABLE IF EXISTS public.metrics;
            DROP TABLE IF EXISTS public.metrics_definition;
            """);
        // TimescaleDB is shared infrastructure; the migration never removes its extension.
    }
}
