using Microsoft.Extensions.Configuration;
using System;

namespace LagoVista.CloudStorage.Storage.ConnectionSettings
{
    public interface IMetricsStorageSettings : IPostgresConnectionSettings
    {
        string DatabaseName { get; }
    }

    public sealed class MetricsStorageSettings : PostgresConnectionSettings, IMetricsStorageSettings
    {
        public MetricsStorageSettings(IConfiguration configuration) : base(configuration)
        {
            if (configuration == null) throw new ArgumentNullException(nameof(configuration));
            DatabaseName = "kpi_metrics";
            SchemaName = "public";
        }

        public string DatabaseName { get; }
    }
}
