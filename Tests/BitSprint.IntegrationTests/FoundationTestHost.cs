using System.Collections.Concurrent;
using BitSprint.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;

namespace BitSprint.IntegrationTests;

[CollectionDefinition(FoundationTestHost.LivePostgresCollection)]
public sealed class LivePostgresCollectionDefinition { }

internal sealed class FoundationTestHost : IAsyncDisposable
{
    public const string LivePostgresCollection = "BitSprintLivePostgres";
    private static readonly SemaphoreSlim OutageLock = new(1);
    private readonly AppFactory factory;
    private readonly SignupWrites signupWrites;
    private readonly string runId = Guid.NewGuid().ToString("N");
    private readonly HashSet<string> allocatedEmails = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> allocatedAliases = new(StringComparer.OrdinalIgnoreCase);
    private int accountNumber;

    private FoundationTestHost(AppFactory factory, SignupWrites signupWrites)
    {
        this.factory = factory;
        this.signupWrites = signupWrites;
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

        var signupWrites = new SignupWrites();
        var factory = new AppFactory(configureTestServices: services =>
        {
            services.ConfigureDbContext<PostgresIdentityDbContext>(options => options.AddInterceptors(signupWrites));
            configureTestServices?.Invoke(services);
        });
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
            return new FoundationTestHost(factory, signupWrites);
        }
        catch
        {
            await factory.DisposeAsync();
            throw;
        }
    }

    public HttpClient CreateClient() => CreateClient(factory);

    public string NewEmailAddress()
    {
        var email = $"bitsprint-{runId}-{++accountNumber}@example.invalid";
        allocatedEmails.Add(email);
        return email;
    }

    public AccountFixture NewAccount(bool invalidAlias = false)
    {
        var email = NewEmailAddress();
        var alias = $"Bs{runId[..12]}_{accountNumber:x}";
        if (invalidAlias)
        {
            alias += "-";
        }

        allocatedAliases.Add(alias);
        return new(email, alias);
    }

    public void TrackSignup(AccountFixture fixture)
    {
        if (!allocatedAliases.Contains(fixture.Alias) || !allocatedEmails.Contains(fixture.Email))
        {
            throw new InvalidOperationException("Signup tracking requires an address and alias allocated by this test host.");
        }

        signupWrites.Track(fixture);
    }

    public void SynchronizeNextTwoSignups() => signupWrites.Race = new SignupRace();

    public IReadOnlyCollection<string> SignupRaceConflicts => signupWrites.Race!.Conflicts.ToArray();

    public async Task WithStorageUnavailableAsync(
        Func<HttpClient, IServiceProvider, Task> exercise,
        CancellationToken cancellationToken = default,
        Action<IServiceCollection>? configureTestServices = null)
    {
        await OutageLock.WaitAsync(cancellationToken);
        try
        {
            // A separate test application keeps the normal runtime data source and connection pool intact.
            await using var outageFactory = new AppFactory(
                "Host=storage-unavailable.invalid;Database=offline;Username=offline;Password=offline;" +
                "SSL Mode=VerifyFull;Timeout=1;Command Timeout=1;Maximum Pool Size=1",
                configureTestServices);
            using var client = CreateClient(outageFactory);
            await exercise(client, outageFactory.Services);
        }
        finally
        {
            OutageLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (signupWrites.AttemptedIds.IsEmpty)
            {
                return;
            }

            await CleanUpSignupsAsync(Services, signupWrites.AttemptedIds);
        }
        finally
        {
            await factory.DisposeAsync();
        }
    }

    internal static async Task CleanUpSignupsAsync(
        IServiceProvider services, IEnumerable<KeyValuePair<string, string>> attemptedIds)
    {
        var failures = 0;
        foreach (var (id, expectedAlias) in attemptedIds)
        {
            try
            {
                await using var scope = services.CreateAsyncScope();
                var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var user = await users.FindByIdAsync(id);
                if (user is null || (user.Id == id && user.NormalizedUserName == expectedAlias
                    && (await users.DeleteAsync(user)).Succeeded))
                {
                    continue;
                }
            }
            catch (Exception)
            {
                // Continue teardown without including fixture identifiers or provider diagnostics in the failure.
            }

            failures++;
        }

        if (failures > 0)
        {
            throw new InvalidOperationException($"Could not complete synthetic account cleanup ({failures} failed).");
        }
    }

    public sealed record AccountFixture(string Email, string Alias);

    private sealed class SignupWrites : SaveChangesInterceptor
    {
        private readonly ConcurrentDictionary<(string Email, string Alias), byte> tracked = new();

        public ConcurrentDictionary<string, string> AttemptedIds { get; } = new();
        public SignupRace? Race { get; set; }

        public void Track(AccountFixture fixture) =>
            tracked.TryAdd((fixture.Email.ToUpperInvariant(), fixture.Alias.ToUpperInvariant()), 0);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            foreach (var entry in eventData.Context!.ChangeTracker.Entries<ApplicationUser>())
            {
                var user = entry.Entity;
                if (entry.State != EntityState.Added || user.NormalizedEmail is not { } email
                    || user.NormalizedUserName is not { } alias || !tracked.ContainsKey((email, alias)))
                {
                    continue;
                }

                AttemptedIds.TryAdd(user.Id, alias);
                if (Race is { } race)
                {
                    await race.WaitForBothAsync(cancellationToken);
                }
            }

            return result;
        }

        public override Task SaveChangesFailedAsync(
            DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            if (Race is { } race && eventData.Exception.InnerException is PostgresException
                {
                    SqlState: PostgresErrorCodes.UniqueViolation,
                    SchemaName: PostgresIdentityDbContext.Schema,
                    TableName: "AspNetUsers",
                    ConstraintName: { } index,
                })
            {
                race.Conflicts.Enqueue(index);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class SignupRace
    {
        private readonly TaskCompletionSource bothReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrivals;

        public ConcurrentQueue<string> Conflicts { get; } = new();

        public Task WaitForBothAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref arrivals) == 2)
            {
                bothReady.SetResult();
            }

            return bothReady.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
    }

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
