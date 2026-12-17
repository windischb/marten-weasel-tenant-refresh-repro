// Repro: Weasel's MasterTableTenancyBase.BuildDatabasesAsync withdraws and disposes a tenant
// database it has already published to the tenancy cache, while another caller already holds it.
// See README.md. Exit codes: 1 = defect reproduced, 0 = not reproduced, 2 = inconclusive.
using JasperFx;
using Marten;
using Marten.Storage;
using Npgsql;
using Testcontainers.PostgreSql;

// Bounds only the synchronisation waits (pause, waiting for the pause, waiting for the released refresh).
var timeout = TimeSpan.FromSeconds(30);

try
{
    await using var postgres = new PostgreSqlBuilder("postgres:19.0").Build();
    await postgres.StartAsync();
    var server = postgres.GetConnectionString();

    Print($"Marten {Version<IDocumentStore>()}, Weasel {Version<Weasel.Core.Migrations.IDatabase>()}, " +
          $"Npgsql {Version<NpgsqlConnection>()}, .NET {Environment.Version}, PostgreSQL {await ServerVersion(server)}");

    var control = await RunScenario(server, "control", changeTenantsDuringRefresh: false);
    var race = await RunScenario(server, "race", changeTenantsDuringRefresh: true);

    // Preconditions: the handed-out database works before the refresh completes in both scenarios,
    // and the control scenario (no concurrent change) keeps both databases usable.
    if (!control.AllUsable || race.Before != Usable)
    {
        Print("RESULT: INCONCLUSIVE. A precondition failed (control scenario or the probe before the refresh completed).");
        return 2;
    }

    if (race.After == Usable && race.Reresolved == Usable)
    {
        Print("RESULT: NOT REPRODUCED. After the race both the handed-out and the re-resolved database work (possible fix).");
        return 0;
    }

    var disposed = new[] { (race.After, "the handed-out database"), (race.Reresolved, "the re-resolved database") }
        .Where(x => x.Item1 != Usable).Select(x => x.Item2);
    Print($"RESULT: DEFECT REPRODUCED. After the race, {string.Join(" and ", disposed)} failed with ObjectDisposedException.");
    return 1;
}
catch (Exception exception)
{
    Print($"INCONCLUSIVE: infrastructure or setup failure: {exception}");
    return 2;
}

async Task<Outcome> RunScenario(string server, string name, bool changeTenantsDuringRefresh)
{
    Print($"--- scenario '{name}' (change tenants during refresh: {changeTenantsDuringRefresh})");
    var tenantA = await CreateDatabase(server, $"{name}_tenant_a");
    var tenantB = await CreateDatabase(server, $"{name}_tenant_b");
    var tenantC = await CreateDatabase(server, $"{name}_tenant_c");
    var schema = $"{name}_tenants";

    // Another node (own StoreOptions, so its own data sources) records the tenants, so the node
    // under test starts with an empty tenant cache, as a second host of a fleet does.
    await using var writer = new MasterTableTenancy(NewOptions(server), server, schema);
    await writer.AddDatabaseRecordAsync("tenant-a", tenantA);
    await writer.AddDatabaseRecordAsync("tenant-b", tenantB);

    await using var node = new PausingTenancy(NewOptions(server), server, schema, timeout);
    var refresh = Task.Run(() => node.BuildDatabasesAsync());
    try
    {
        // The refresh has built and published its first tenant and is building the second.
        // If the refresh fails or ends without a second build, surface that instead of waiting.
        await Task.WhenAny(node.SecondBuildStarted.Task, refresh).WaitAsync(timeout);
        if (!node.SecondBuildStarted.Task.IsCompleted)
        {
            await refresh;
            throw new InvalidOperationException("The refresh completed without building a second tenant.");
        }

        var published = await node.SecondBuildStarted.Task;
        Print($"refresh paused; '{published}' is already published to the cache");

        // A concurrent resolver takes that tenant from the cache.
        var handedOut = (await node.GetTenantAsync(published)).Database;
        var before = await Probe(handedOut);
        Print($"resolver got '{published}': {before}");

        if (changeTenantsDuringRefresh)
        {
            // Any tenant record change moves the tenancy's generation; here a third tenant is added.
            await node.AddDatabaseRecordAsync("tenant-c", tenantC);
            Print("tenant-c added while the refresh is paused");
        }

        node.ReleaseSecondBuild.TrySetResult();
        await refresh.WaitAsync(timeout);
        Print("refresh completed");

        var after = await Probe(handedOut);
        Print($"handed-out database for '{published}' after the refresh: {after}");

        var reresolved = (await node.GetTenantAsync(published)).Database;
        var reresolvedState = await Probe(reresolved);
        Print($"re-resolved database for '{published}': same instance = {ReferenceEquals(reresolved, handedOut)}, " +
              $"same NpgsqlDataSource = {ReferenceEquals(DataSource(reresolved), DataSource(handedOut))}, " +
              $"state = {reresolvedState}");

        return new Outcome(before, after, reresolvedState);
    }
    finally
    {
        // Never leave the refresh thread blocked, whatever failed above.
        node.ReleaseSecondBuild.TrySetResult();
    }
}

static async Task<string> Probe(IMartenDatabase database)
{
    try
    {
        await using var connection = await DataSource(database).OpenConnectionAsync();
        await using var command = new NpgsqlCommand("select 1", connection);
        await command.ExecuteScalarAsync();
        return Usable;
    }
    catch (ObjectDisposedException exception)
    {
        return $"ObjectDisposedException ({exception.ObjectName})";
    }
}

static StoreOptions NewOptions(string server)
{
    var options = new StoreOptions { AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate };
    options.Connection(server);
    return options;
}

static NpgsqlDataSource DataSource(IMartenDatabase database) => ((MartenDatabase)database).DataSource;

static async Task<string> CreateDatabase(string server, string name)
{
    await using var connection = new NpgsqlConnection(server);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand($"create database {name}", connection);
    await command.ExecuteNonQueryAsync();
    return new NpgsqlConnectionStringBuilder(server) { Database = name }.ConnectionString;
}

static async Task<string> ServerVersion(string server)
{
    await using var connection = new NpgsqlConnection(server);
    await connection.OpenAsync();
    return connection.PostgreSqlVersion.ToString();
}

static string Version<T>() =>
    typeof(T).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .Cast<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion.Split('+')[0]
    ?? typeof(T).Assembly.GetName().Version!.ToString();

static void Print(string line) => Console.WriteLine(line);

partial class Program
{
    internal const string Usable = "usable";
}

record Outcome(string Before, string After, string Reresolved)
{
    public bool AllUsable => Before == Program.Usable && After == Program.Usable && Reresolved == Program.Usable;
}

/// <summary>
/// Marten's MasterTableTenancy with one change: the second BuildDatabase call blocks until released.
/// It adds no behaviour; it only holds the refresh at a point it passes through anyway, after the
/// first tenant is published and before the refresh checks its generation.
/// </summary>
sealed class PausingTenancy(StoreOptions options, string connectionString, string schema, TimeSpan timeout)
    : MasterTableTenancy(options, connectionString, schema)
{
    private int _builds;
    private string? _first;

    public TaskCompletionSource<string> SecondBuildStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseSecondBuild { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override MartenDatabase BuildDatabase(string tenantId, string connectionString)
    {
        var build = Interlocked.Increment(ref _builds);
        if (build == 1)
        {
            _first = tenantId;
        }
        else if (build == 2)
        {
            SecondBuildStarted.TrySetResult(_first!);
            if (!ReleaseSecondBuild.Task.Wait(timeout))
            {
                throw new TimeoutException("The paused refresh was not released in time.");
            }
        }

        return base.BuildDatabase(tenantId, connectionString);
    }
}
