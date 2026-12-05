// Frozen initial migration model. Do not delegate to the mutable runtime context.
using System;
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
        modelBuilder.Entity("LagoVista.Relational.DataContexts.MetricsDTO", entity =>
        {
            entity.HasNoKey();
            entity.ToTable("metrics", "public");
            entity.Property<DateTimeOffset>("Time").HasColumnName("time").HasColumnType("timestamp with time zone").IsRequired(true);
            entity.Property<string>("MetricName").HasColumnName("metric").HasColumnType("text").IsRequired(true);
            entity.Property<string>("MetricId").HasColumnName("metricid").HasColumnType("text").IsRequired(true);
            entity.Property<string>("Span").HasColumnName("span").HasColumnType("character(1)").IsRequired(true);
            entity.Property<string>("OrgId").HasColumnName("orgid").HasColumnType("text").IsRequired(true);
            entity.Property<string>("OrgName").HasColumnName("org").HasColumnType("text").IsRequired(true);
            entity.Property<string>("UserId").HasColumnName("userid").HasColumnType("text").IsRequired(false);
            entity.Property<string>("UserName").HasColumnName("username").HasColumnType("text").IsRequired(false);
            entity.Property<string>("CategoryId").HasColumnName("categoryid").HasColumnType("text").IsRequired(false);
            entity.Property<string>("CategoryName").HasColumnName("category").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr1Id").HasColumnName("attr1id").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr1").HasColumnName("attr1").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr2Id").HasColumnName("attr2id").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr2").HasColumnName("attr2").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr3Id").HasColumnName("attr3id").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr3").HasColumnName("attr3").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr4Id").HasColumnName("attr4id").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr4").HasColumnName("attr4").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr5Id").HasColumnName("attr5id").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr5").HasColumnName("attr5").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr6Id").HasColumnName("attr6id").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr6").HasColumnName("attr6").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr7Id").HasColumnName("attr7id").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr7").HasColumnName("attr7").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr8Id").HasColumnName("attr8id").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr8").HasColumnName("attr8").HasColumnType("text").IsRequired(false);
            entity.Property<double>("Value").HasColumnName("value").HasColumnType("double precision").IsRequired(true);
        });
        modelBuilder.Entity("LagoVista.Relational.MetricDefinitionDTO", entity =>
        {
            entity.ToTable("metrics_definition", "public");
            entity.Property<string>("Id").HasColumnName("id").HasColumnType("character(32)").IsRequired(true);
            entity.Property<string>("Name").HasColumnName("name").HasColumnType("text").IsRequired(true);
            entity.Property<string>("Summary").HasColumnName("summary").HasColumnType("text").IsRequired(true);
            entity.Property<string>("Help").HasColumnName("help").HasColumnType("text").IsRequired(true);
            entity.Property<string>("Description").HasColumnName("description").HasColumnType("text").IsRequired(true);
            entity.Property<string>("Key").HasColumnName("key").HasColumnType("text").IsRequired(true);
            entity.Property<string>("Icon").HasColumnName("icon").HasColumnType("text").IsRequired(true);
            entity.Property<string>("CategoryId").HasColumnName("categoryid").HasColumnType("text").IsRequired(true);
            entity.Property<string>("CategoryKey").HasColumnName("categorykey").HasColumnType("text").IsRequired(true);
            entity.Property<string>("CategoryName").HasColumnName("categoryname").HasColumnType("text").IsRequired(true);
            entity.Property<string>("Attr1Name").HasColumnName("attr1name").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr1Key").HasColumnName("attr1key").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr2Name").HasColumnName("attr2name").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr2Key").HasColumnName("attr2key").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr3Name").HasColumnName("attr3name").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr3Key").HasColumnName("attr3key").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr4Name").HasColumnName("attr4name").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr4Key").HasColumnName("attr4key").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr5Name").HasColumnName("attr5name").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr5Key").HasColumnName("attr5key").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr6Name").HasColumnName("attr6name").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr6Key").HasColumnName("attr6key").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr7Name").HasColumnName("attr7name").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr7Key").HasColumnName("attr7key").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr8Name").HasColumnName("attr8name").HasColumnType("text").IsRequired(false);
            entity.Property<string>("Attr8Key").HasColumnName("attr8key").HasColumnType("text").IsRequired(false);
            entity.Property<bool>("ReadOnly").HasColumnName("readonly").HasColumnType("boolean").IsRequired(true);
            entity.HasKey("Id").HasName("pk_metrics_definition");
        });
    }
}
