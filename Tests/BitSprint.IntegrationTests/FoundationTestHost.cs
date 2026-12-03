using BitSprint.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace BitSprint.IntegrationTests;

internal sealed class FoundationTestHost : IAsyncDisposable
{
    private static readonly SemaphoreSlim OutageLock = new(1);
    private readonly AppFactory factory;
    private readonly string runId = Guid.NewGuid().ToString("N");
    private int accountNumber;

    private FoundationTestHost(AppFactory factory)
    {
        this.factory = factory;
    }

    public IServiceProvider Services => factory.Services;

    public static async Task<FoundationTestHost> CreateAsync(
        CancellationToken cancellationToken = default,
        Action<IServiceCollection>? configureTestServices = null)
    {
        if (Environment.GetEnvironmentVariable("BITSPRINT_TEST_WRITES_APPROVED") != "true")
        {
            throw new InvalidOperationException("Enable integration writes only after the owner approves the synthetic tests.");
        }

        var host = RequireSetting("BITSPRINT_TEST_APPROVED_HOST");
        var database = RequireSetting("BITSPRINT_TEST_APPROVED_DATABASE");
        var username = RequireSetting("BITSPRINT_TEST_APPROVED_USERNAME");
        var role = RequireSetting("BITSPRINT_TEST_APPROVED_ROLE");
        if (!int.TryParse(RequireSetting("BITSPRINT_TEST_APPROVED_PORT"), out var port)
            || port is < 1 or > 65535)
        {
            throw new InvalidOperationException("The approved test port must be a valid TCP port.");
        }

        var factory = new AppFactory(configureTestServices: configureTestServices);
        try
        {
            var dataSource = factory.Services.GetRequiredService<NpgsqlDataSource>();
            var configured = new NpgsqlConnectionStringBuilder(dataSource.ConnectionString);
            if (!string.Equals(configured.Host, host, StringComparison.OrdinalIgnoreCase)
                || configured.Database != database || configured.Username != username || configured.Port != port)
            {
                throw new InvalidOperationException("The configured connection does not match the approved test target.");
            }

            await VerifyTargetAsync(dataSource, database, role, cancellationToken);
            return new FoundationTestHost(factory);
        }
        catch
        {
            await factory.DisposeAsync();
            throw;
        }
    }

    public HttpClient CreateClient() => CreateClient(factory);

    public string NewEmailAddress() =>
        $"bitsprint-{runId}-{Interlocked.Increment(ref accountNumber)}@example.invalid";

    public async Task WithStorageUnavailableAsync(
        Func<HttpClient, Task> exercise, CancellationToken cancellationToken = default)
    {
        await OutageLock.WaitAsync(cancellationToken);
        try
        {
            // A separate test application keeps the normal runtime data source and connection pool intact.
            await using var outageFactory = new AppFactory(
                "Host=storage-unavailable.invalid;Database=offline;Username=offline;Password=offline;" +
                "SSL Mode=VerifyFull;Timeout=1;Command Timeout=1;Maximum Pool Size=1");
            using var client = CreateClient(outageFactory);
            await exercise(client);
        }
        finally
        {
            OutageLock.Release();
        }
    }

    public ValueTask DisposeAsync() => factory.DisposeAsync();

    private static HttpClient CreateClient(AppFactory appFactory) => appFactory.CreateClient(
        new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

    private static string RequireSetting(string key) =>
        Environment.GetEnvironmentVariable(key) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Set {key} from the operator-approved test target.");

    private static async Task VerifyTargetAsync(
        NpgsqlDataSource dataSource, string database, string role, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = dataSource.CreateCommand("""
                SELECT current_database(), current_user,
                       to_regclass('bitsprint."AspNetUsers"') IS NOT NULL,
                       has_schema_privilege(current_user, 'bitsprint', 'USAGE'),
                       has_schema_privilege(current_user, 'bitsprint', 'CREATE')
                """);
            await using var result = await command.ExecuteReaderAsync(cancellationToken);
            if (!await result.ReadAsync(cancellationToken)
                || result.GetString(0) != database || result.GetString(1) != role
                || !result.GetBoolean(2) || !result.GetBoolean(3) || result.GetBoolean(4))
            {
                throw new InvalidOperationException("The database, role, or Identity schema differs from the approved test target.");
            }
        }
        catch (NpgsqlException)
        {
            throw new InvalidOperationException("The approved test target could not be verified.");
        }
    }

    private sealed class AppFactory(
        string? connectionOverride = null,
        Action<IServiceCollection>? configureTestServices = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(Environments.Development);
            if (connectionOverride is not null)
            {
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                    new Dictionary<string, string?> { ["ConnectionStrings:BitSprintPostgres"] = connectionOverride }));
            }

            if (configureTestServices is not null)
            {
                builder.ConfigureTestServices(configureTestServices);
            }
        }
    }
}
