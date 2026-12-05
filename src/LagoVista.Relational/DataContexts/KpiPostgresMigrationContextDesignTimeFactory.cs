using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace LagoVista.Relational.DataContexts;

public sealed class KpiPostgresMigrationContextDesignTimeFactory : IDesignTimeDbContextFactory<KpiPostgresMigrationContext>
{
    public KpiPostgresMigrationContext CreateDbContext(string[] args) => new(
        new DbContextOptionsBuilder<KpiPostgresMigrationContext>()
            .UseNpgsql("Host=localhost;Database=kpi_design_time;Username=unused;Password=unused").Options);
}
