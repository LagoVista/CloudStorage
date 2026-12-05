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
            CREATE TABLE public.metrics (
                "time" timestamp with time zone NOT NULL,
                metric text NOT NULL,
                metricid text NOT NULL,
                span character(1) NOT NULL,
                orgid text NOT NULL,
                org text NOT NULL,
                userid text,
                username text,
                categoryid text,
                category text,
                attr1id text,
                attr1 text,
                attr2id text,
                attr2 text,
                attr3id text,
                attr3 text,
                attr4id text,
                attr4 text,
                attr5id text,
                attr5 text,
                attr6id text,
                attr6 text,
                attr7id text,
                attr7 text,
                attr8id text,
                attr8 text,
                value double precision NOT NULL
            );
            SELECT create_hypertable('public.metrics', 'time');
            CREATE INDEX ix_metrics_metricid_time ON public.metrics (metricid, "time" DESC);
            CREATE TABLE public.metrics_definition (
                id character(32) NOT NULL,
                name text NOT NULL,
                summary text NOT NULL,
                help text NOT NULL,
                description text NOT NULL,
                key text NOT NULL,
                icon text NOT NULL,
                categoryid text NOT NULL,
                categorykey text NOT NULL,
                categoryname text NOT NULL,
                attr1name text,
                attr1key text,
                attr2name text,
                attr2key text,
                attr3name text,
                attr3key text,
                attr4name text,
                attr4key text,
                attr5name text,
                attr5key text,
                attr6name text,
                attr6key text,
                attr7name text,
                attr7key text,
                attr8name text,
                attr8key text,
                readonly boolean NOT NULL,
                CONSTRAINT pk_metrics_definition PRIMARY KEY (id)
            );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("metrics_definition", "public");
        migrationBuilder.DropTable("metrics", "public");
        // The extension can be shared by other objects; never remove it here.
    }
}
