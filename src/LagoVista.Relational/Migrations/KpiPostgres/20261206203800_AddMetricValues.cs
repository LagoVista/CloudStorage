using System;
using LagoVista.Relational.DataContexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LagoVista.Relational.Migrations.KpiPostgres;

[DbContext(typeof(KpiPostgresMigrationContext))]
[Migration("20261206203800_AddMetricValues")]
public sealed class AddMetricValues : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE public.metrics
                ADD COLUMN value numeric NOT NULL DEFAULT 1;

            ALTER TABLE public.metrics_rollup
                ADD COLUMN value_sum numeric NOT NULL DEFAULT 0;

            -- Before this migration every event represented one occurrence.
            -- Preserve the historical aggregate meaning while introducing numeric values.
            UPDATE public.metrics_rollup
            SET value_sum = count::numeric;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        throw new NotSupportedException("KPI metric value migration is forward-only.");
    }
}
