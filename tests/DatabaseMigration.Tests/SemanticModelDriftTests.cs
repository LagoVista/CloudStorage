using LagoVista.Relational;
using LagoVista.Relational.DataContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DatabaseMigration.Tests;

[TestClass]
public sealed class SemanticModelDriftTests
{
    [TestMethod]
    public void PostgreSql_semantic_tables_and_view_use_public_schema()
    {
        var options = new DbContextOptionsBuilder<SemanticPostgresMigrationContext>()
            .UseNpgsql("Host=localhost;Port=5432;Database=semantic_test;Username=unused;Password=unused")
            .Options;
        using var context = new SemanticPostgresMigrationContext(options);
        var types = new[]
        {
            typeof(SemanticRegistryDTO), typeof(SubjectDTO), typeof(ConceptDTO),
            typeof(DefinitionDTO), typeof(EmbeddingDTO), typeof(ArtifactDTO),
            typeof(ArtifactInformationElementDTO)
        };
        foreach (var type in types)
        {
            var entity = context.Model.FindEntityType(type);
            Assert.IsNotNull(entity);
            Assert.AreEqual("public", entity.GetSchema(), type.Name);
        }
        var view = context.Model.FindEntityType(typeof(SemanticDefinitionViewDTO));
        Assert.IsNotNull(view);
        Assert.AreEqual("public", view.GetViewSchema());
        Assert.IsNull(view.GetTableName());
    }

    [TestMethod]
    public void PostgreSql_semantic_model_matches_checked_in_snapshot()
    {
        // EF Core compares the compiled model to the checked-in snapshot;
        // no database or Config Server connection is required.
        var options = new DbContextOptionsBuilder<SemanticPostgresMigrationContext>()
            .UseNpgsql("Host=localhost;Port=5432;Database=semantic_test;Username=unused;Password=unused")
            .Options;
        using var context = new SemanticPostgresMigrationContext(options);
        var drift = context.Database.HasPendingModelChanges();
        if (drift)
        {
            var snapshot = context.GetService<IMigrationsAssembly>().ModelSnapshot?.Model;
            var current = context.GetService<IDesignTimeModel>().Model;
            var changes = snapshot is null
                ? "No compiled migration snapshot was found."
                : string.Join("; ", context.GetService<IMigrationsModelDiffer>()
                    .GetDifferences(snapshot.GetRelationalModel(), current.GetRelationalModel())
                    .Select(op => op switch
                    {
                        AlterColumnOperation x => $"AlterColumn {x.Schema}.{x.Table}.{x.Name} {x.ColumnType}",
                        AddColumnOperation x => $"AddColumn {x.Schema}.{x.Table}.{x.Name} {x.ColumnType}",
                        DropColumnOperation x => $"DropColumn {x.Schema}.{x.Table}.{x.Name}",
                        CreateIndexOperation x => $"CreateIndex {x.Schema}.{x.Table}.{x.Name}",
                        DropIndexOperation x => $"DropIndex {x.Schema}.{x.Table}.{x.Name}",
                        DropPrimaryKeyOperation x => $"DropPrimaryKey {x.Schema}.{x.Table}.{x.Name}",
                        AddPrimaryKeyOperation x => $"AddPrimaryKey {x.Schema}.{x.Table}.{x.Name}",
                        DropForeignKeyOperation x => $"DropForeignKey {x.Schema}.{x.Table}.{x.Name}",
                        AddForeignKeyOperation x => $"AddForeignKey {x.Schema}.{x.Table}.{x.Name}",
                        CreateTableOperation x => $"CreateTable {x.Schema}.{x.Name}",
                        _ => op.GetType().Name
                    }).Take(30));
            Assert.Fail("The semantic EF model differs from its PostgreSQL migration snapshot: " + changes);
        }
    }
}
