using LagoVista.Relational.KpiMigration;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LagoVista.Relational.DataContexts;
using LagoVista.Relational.MigrationRuntime;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

// Export the static Config Server registration contract. Like other short-lived
// LagoVista workers, this command must work without bootstrap credentials,
// database access or external services.
if (args.Contains("--export-config-manifest", StringComparer.OrdinalIgnoreCase))
{
    Console.WriteLine(MigrationConfigurationContract.ExportConfigManifest());
    return;
}

// Source-only engineering analysis, invoked by Build Server on the exact
// committed checkout. No Config Server lookup and no database connection.
if (args.Contains("--analyze-model", StringComparer.OrdinalIgnoreCase))
{
    var analysisOptions = new DbContextOptionsBuilder<KpiPostgresMigrationContext>()
        .UseNpgsql("Host=localhost;Database=unused;Username=unused;Password=unused")
        .Options;
    await using var analysis = new KpiPostgresMigrationContext(analysisOptions);
    var knownMigrations = analysis.Database.GetMigrations().ToArray();
    if (knownMigrations.Length == 0)
        throw new InvalidOperationException("No KPI PostgreSQL EF migrations exist in this image.");
    var changed = analysis.Database.HasPendingModelChanges();
    Console.WriteLine($"MODEL_ANALYSIS job=kpi-schema-migrator context=KpiPostgresMigrationContext provider=postgresql target={knownMigrations[^1]} drift={(changed ? "required" : "none")}");
    Environment.ExitCode = changed ? 2 : 0;
    return;
}

// A target is authorized by the platform even before its physical database exists.
// This runner owns create-if-missing + forward-only EF convergence for one schema family.
var target = (Environment.GetEnvironmentVariable("MIGRATION_TARGET") ?? "").Trim().ToLowerInvariant();
var authorized = KpiMigrationTarget.Resolve(target);
var expectedDatabase = authorized.Database;

var action = (Environment.GetEnvironmentVariable("MIGRATION_ACTION") ?? "status").Trim().ToLowerInvariant();
if (action is not ("status" or "apply"))
    throw new InvalidOperationException("MIGRATION_ACTION must be 'status' or 'apply'.");

// Shared .NET runtime uses Config Server when a remote bootstrap is provided.
// Direct secret mode remains available for the existing DEV-only pilot scripts.
var resolvedConfiguration = await MigrationConfigurationLoader.LoadAsync(
    MigrationConfigurationContract.ApplicationKey, target, expectedDatabase, "postgresql");
var dbConnection = new NpgsqlConnectionStringBuilder(resolvedConfiguration.ConnectionString);
if (!string.Equals(dbConnection.Database, expectedDatabase, StringComparison.Ordinal))
    throw new InvalidOperationException("The supplied migration connection does not match the authorized KPI target.");
if (string.IsNullOrWhiteSpace(dbConnection.Host) || string.IsNullOrWhiteSpace(dbConnection.Username))
    throw new InvalidOperationException("Migration connection requires PostgreSQL host and username.");
if (resolvedConfiguration.Source == "config-server" &&
    !string.Equals(dbConnection.Host, resolvedConfiguration.ServerHost, StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Config Server connection host does not match the registered migration target server.");

Console.WriteLine($"Migration configuration: {resolvedConfiguration.Source}; deployment: {resolvedConfiguration.Deployment}; target: {target}; server host: {dbConnection.Host}; database: {expectedDatabase}");

// Hold the same PostgreSQL advisory lock for the *entire* apply, not just
// CREATE DATABASE. This serializes schema initialization and EF migrations
// across separately launched Jobs, including when the DB is absent.
await using var applyLease = action == "apply"
    ? await KpiMigrationApplyLease.AcquireAsync(
        dbConnection, expectedDatabase)
    : null;

var options = new DbContextOptionsBuilder<KpiPostgresMigrationContext>()
    .UseNpgsql(dbConnection.ConnectionString, provider => provider.EnableRetryOnFailure())
    .Options;
await using var context = new KpiPostgresMigrationContext(options);
var databaseCreator = context.GetService<IRelationalDatabaseCreator>();
var exists = await databaseCreator.ExistsAsync();

Console.WriteLine($"Target: {authorized.Id}; action: {action}; database state: {(exists ? "exists" : "missing")}");
if (!exists && action == "status")
{
    // Read-only readiness: the configured migrator identity must have
    // permission to create and own the target database.
    // No credentials or SQL mutation is included in the status result.
    var creationReady = await KpiMigrationApplyLease.CheckCreatePermissionAsync(
        dbConnection, expectedDatabase);
    Console.WriteLine(creationReady ? "CREATE_PRIVILEGE: READY" : "CREATE_PRIVILEGE: BLOCKED");
    Console.WriteLine("MISSING: target database is authorized but not yet present; applying this image will create it.");
    return;
}

if (!exists)
{
    // The same PostgreSQL identity creates, owns, and migrates the database.
    // No second bootstrap credential is needed.
    await CreateDatabaseIfMissingAsync(dbConnection, expectedDatabase);
    exists = await databaseCreator.ExistsAsync();
    if (!exists)
        throw new InvalidOperationException("Database creation returned without the target database becoming available.");
    Console.WriteLine("Created the approved target database.");
}

var known = context.Database.GetMigrations().ToArray();
if (known.Length == 0)
    throw new InvalidOperationException("The image does not contain the required PostgreSQL KPI migrations.");
var applied = (await context.Database.GetAppliedMigrationsAsync()).ToArray();
var knownSet = new HashSet<string>(known, StringComparer.Ordinal);
var unknown = applied.Where(x => !knownSet.Contains(x)).ToArray();
if (unknown.Length > 0)
    throw new InvalidOperationException($"Target contains unknown or newer EF migration IDs: {string.Join(", ", unknown)}.");
if (!applied.SequenceEqual(known.Take(applied.Length), StringComparer.Ordinal))
    throw new InvalidOperationException("Target migration history is not a supported prefix of this image's migrations.");

// An existing database with KPI tables but no recorded migrations must
// never be adopted or reinitialized implicitly.
if (applied.Length == 0 && await ContainsExistingKpiTablesAsync(dbConnection.ConnectionString))
    throw new InvalidOperationException("Existing KPI schema has no recognized EF migration history; refusing to overwrite or adopt it.");

var pending = known.Skip(applied.Length).ToArray();
Console.WriteLine($"Current revision: {(applied.Length == 0 ? "uninitialized" : applied[^1])}; target revision: {known[^1]}");
foreach (var migration in pending)
    Console.WriteLine($"PENDING {migration}");

if (action == "status")
{
    // A matching EF history row alone is not proof that the schema is usable.
    // When CURRENT, independently probe all three KPI tables and both hypertables.
    // Incomplete targets stay BEHIND without attempting queries against objects
    // that the pending migrations have not created yet.
    if (pending.Length == 0)
        await VerifyKpiSchemaAsync(context);
    Console.WriteLine(pending.Length == 0 ? "CURRENT: no migrations required; KPI schema verified." : $"BEHIND: {pending.Length} migration(s) required.");
    return;
}

if (pending.Length > 0)
{
    await context.Database.MigrateAsync();
    Console.WriteLine($"Applied {pending.Length} pending migration(s).");
}
else
{
    Console.WriteLine("No-op: database already at target revision.");
}

var finalApplied = (await context.Database.GetAppliedMigrationsAsync()).ToArray();
if (!finalApplied.SequenceEqual(known, StringComparer.Ordinal))
    throw new InvalidOperationException("Database migration history did not converge to the image's target revision.");

await VerifyKpiSchemaAsync(context);
// Build Server V2 consumes this exact verification receipt; do not change its wording.
Console.WriteLine($"VERIFIED: schema revision {known[^1]} and metrics_definition plus both metrics hypertables verified.");

static async Task VerifyKpiSchemaAsync(KpiPostgresMigrationContext context)
{
    await context.MetricDefinitions.AsNoTracking().Take(1).ToListAsync();
    await context.Metrics.AsNoTracking().Take(1).ToListAsync();
    await context.MetricsRollups.AsNoTracking().Take(1).ToListAsync();
    await using var connection = new NpgsqlConnection(context.Database.GetConnectionString());
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand("""
        SELECT
            EXISTS (
                SELECT 1 FROM timescaledb_information.hypertables
                WHERE hypertable_schema = 'public' AND hypertable_name = 'metrics'
            )
            AND EXISTS (
                SELECT 1 FROM timescaledb_information.hypertables
                WHERE hypertable_schema = 'public' AND hypertable_name = 'metrics_rollup'
            )
            AND to_regclass('public.metrics_definition') IS NOT NULL
            AND (
                SELECT data_type = 'jsonb' FROM information_schema.columns
                WHERE table_schema = 'public' AND table_name = 'metrics' AND column_name = 'dimensions'
            )
            AND (
                SELECT data_type = 'jsonb' FROM information_schema.columns
                WHERE table_schema = 'public' AND table_name = 'metrics_rollup' AND column_name = 'dimensions'
            )
        """, connection);
    if (await command.ExecuteScalarAsync() is not true)
        throw new InvalidOperationException("KPI definition table or one of the two TimescaleDB hypertables is missing or incorrectly mapped.");
    await using var bucket = new NpgsqlCommand("SELECT time_bucket('1 hour', CURRENT_TIMESTAMP)", connection);
    if (await bucket.ExecuteScalarAsync() is null)
        throw new InvalidOperationException("TimescaleDB time_bucket verification failed.");
    Console.WriteLine("SCHEMA_VERIFICATION: PASS; metrics_definition plus metrics and metrics_rollup hypertables are queryable.");
}

static async Task<bool> ContainsExistingKpiTablesAsync(string connectionString)
{
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    await using var cmd = new NpgsqlCommand(
        "SELECT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name IN ('metrics','metrics_rollup','metrics_definition'))",
        connection);
    return (bool)(await cmd.ExecuteScalarAsync() ?? false);
}

static async Task CreateDatabaseIfMissingAsync(NpgsqlConnectionStringBuilder target, string databaseName)
{
    // Connect to the existing postgres maintenance database as the SAME
    // migration user, on the same server with the same credentials.
    var maintenance = KpiMigrationApplyLease.MaintenanceConnection(target, databaseName);
    await using var connection = new NpgsqlConnection(maintenance.ConnectionString);
    await connection.OpenAsync();

    // A caller-owned advisory lock covers creation and subsequent EF migration.
    await using var existsCmd = new NpgsqlCommand(
        "SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname=@database)", connection);
    existsCmd.Parameters.AddWithValue("database", databaseName);
    if ((bool)(await existsCmd.ExecuteScalarAsync() ?? false))
        return;

    // Names come from the finite, image-owned allowlist.
    var quotedDatabase = "\"" + databaseName.Replace("\"", "\"\"") + "\"";
    var quotedOwner = "\"" + target.Username.Replace("\"", "\"\"") + "\"";
    await using var createCmd = new NpgsqlCommand(
        $"CREATE DATABASE {quotedDatabase} OWNER {quotedOwner}", connection);
    try
    {
        await createCmd.ExecuteNonQueryAsync();
    }
    catch (PostgresException ex) when (ex.SqlState == "42501")
    {
        throw new InvalidOperationException(
            "The configured db-migrator PostgreSQL account cannot CREATE DATABASE. " +
            "Grant CREATEDB to the selected account, then rerun DEV status.", ex);
    }
}

internal sealed class KpiMigrationApplyLease : IAsyncDisposable
{
    private const string LockNamespace = "nuviot:kpi-schema-migrator:";
    private readonly NpgsqlConnection _connection;
    private readonly string _lockName;

    private KpiMigrationApplyLease(NpgsqlConnection connection, string lockName)
    {
        _connection = connection;
        _lockName = lockName;
    }

    public static async Task<bool> CheckCreatePermissionAsync(
        NpgsqlConnectionStringBuilder target, string database)
    {
        var maintenance = MaintenanceConnection(target, database);
        try
        {
            await using var connection = new NpgsqlConnection(maintenance.ConnectionString);
            await connection.OpenAsync();
            // Database creator and owner are the same identity, so only
            // CREATEDB (or SUPERUSER) is required, not SET ROLE membership.
            await using var command = new NpgsqlCommand(
                "SELECT (rolcreatedb OR rolsuper) AND EXISTS (SELECT 1 FROM pg_available_extensions WHERE name = 'timescaledb') FROM pg_roles WHERE rolname = current_user",
                connection);
            return (bool)(await command.ExecuteScalarAsync() ?? false);
        }
        catch (PostgresException)
        {
            // Missing/denied maintenance database access blocks creation.
            return false;
        }
        catch (NpgsqlException)
        {
            return false;
        }
    }

    internal static NpgsqlConnectionStringBuilder MaintenanceConnection(
        NpgsqlConnectionStringBuilder target, string database)
    {
        if (!KpiMigrationTarget.IsAuthorizedDatabase(database) ||
            !string.Equals(target.Database, database, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(target.Host) ||
            string.IsNullOrWhiteSpace(target.Username))
            throw new InvalidOperationException("Only approved KPI database identities may be managed.");

        // Only switch database names; preserve host, port, username,
        // password and SSL policy from the one registered migration account.
        return new NpgsqlConnectionStringBuilder(target.ConnectionString) { Database = "postgres" };
    }

    public static async Task<KpiMigrationApplyLease> AcquireAsync(
        NpgsqlConnectionStringBuilder target, string database)
    {
        var maintenance = MaintenanceConnection(target, database);

        var connection = new NpgsqlConnection(maintenance.ConnectionString);
        try
        {
            await connection.OpenAsync();
            var lockName = LockNamespace + database;
            await using var command = new NpgsqlCommand("SELECT pg_advisory_lock(hashtext(@name))", connection);
            command.Parameters.AddWithValue("name", lockName);
            await command.ExecuteNonQueryAsync();
            return new KpiMigrationApplyLease(connection, lockName);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtext(@name))", _connection);
            command.Parameters.AddWithValue("name", _lockName);
            await command.ExecuteNonQueryAsync();
        }
        finally
        {
            await _connection.DisposeAsync();
        }
    }
}
