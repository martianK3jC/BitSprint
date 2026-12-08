using BitSprint.Components.Account;
using BitSprint.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BitSprint.IntegrationTests;

public sealed class ConfirmationSendCooldownTests
{
    private readonly TestClock clock = new();

    [Fact]
    public void SameNormalizedAddressCanRetryAtSixtySeconds()
    {
        var cooldown = new ConfirmationSendCooldown(clock);
        var savedUser = CreateUser("pending@example.invalid");
        var loadedUser = CreateUser("PENDING@example.invalid");
        loadedUser.Id = savedUser.Id;

        Assert.True(cooldown.TryBeginAttempt(savedUser));
        clock.Advance(TimeSpan.FromSeconds(60) - TimeSpan.FromTicks(1));
        Assert.False(cooldown.TryBeginAttempt(loadedUser));
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.True(cooldown.TryBeginAttempt(loadedUser));
        Assert.False(cooldown.TryBeginAttempt(savedUser));
    }

    [Fact]
    public void EachAddressExpiresOnItsOwnSchedule()
    {
        var cooldown = new ConfirmationSendCooldown(clock);
        var first = CreateUser("first@example.invalid");
        var second = CreateUser("second@example.invalid");

        Assert.True(cooldown.TryBeginAttempt(first));
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True(cooldown.TryBeginAttempt(second));
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True(cooldown.TryBeginAttempt(first));
        Assert.False(cooldown.TryBeginAttempt(second));
    }

    [Fact]
    public void MissingOrConfirmedAccountDoesNotConsumeAnAttempt()
    {
        var cooldown = new ConfirmationSendCooldown(clock);
        var pending = CreateUser("pending@example.invalid");
        var confirmed = CreateUser("PENDING@example.invalid");
        confirmed.EmailConfirmed = true;

        Assert.False(cooldown.TryBeginAttempt(null));
        Assert.False(cooldown.TryBeginAttempt(new ApplicationUser { Email = pending.Email }));
        Assert.False(cooldown.TryBeginAttempt(confirmed));
        Assert.True(cooldown.TryBeginAttempt(pending));
    }

    [Fact]
    public async Task ConcurrentAttemptsForOneNormalizedAddressReserveOneSlot()
    {
        var cooldown = new ConfirmationSendCooldown(clock);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 32).Select(async index =>
        {
            var user = CreateUser(index % 2 == 0 ? "pending@example.invalid" : "PENDING@example.invalid");
            await start.Task;
            return cooldown.TryBeginAttempt(user);
        }).ToArray();

        start.SetResult();

        Assert.Single(await Task.WhenAll(attempts), allowed => allowed);
    }

    [Fact]
    public async Task AppSharesCooldownAcrossRequestScopes()
    {
        await using var factory = new WebApplicationFactory<Program>();
        await using var offlineApp = factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(Environments.Production);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:BitSprintPostgres"] =
                        $"Host=offline.invalid;Database=offline;Username=offline;Password={Guid.NewGuid():N};SSL Mode=VerifyFull",
                    ["AccountEmail:PublicOrigin"] = "https://bitsprint.example.invalid",
                    ["Gmail:SenderAddress"] = "sender@example.invalid",
                    ["Gmail:ClientId"] = "synthetic-client",
                    ["Gmail:ClientSecret"] = "synthetic-secret",
                    ["Gmail:RefreshToken"] = "synthetic-refresh"
                }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        });

        using var signupScope = offlineApp.Services.CreateScope();
        using var resendScope = offlineApp.Services.CreateScope();
        var signupCooldown = signupScope.ServiceProvider.GetRequiredService<ConfirmationSendCooldown>();
        var resendCooldown = resendScope.ServiceProvider.GetRequiredService<ConfirmationSendCooldown>();
        var user = CreateUser("pending@example.invalid");

        Assert.True(signupCooldown.TryBeginAttempt(user));
        Assert.False(resendCooldown.TryBeginAttempt(user));
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.True(resendCooldown.TryBeginAttempt(user));
    }

    private static ApplicationUser CreateUser(string email) => new()
    {
        Email = email,
        NormalizedEmail = new UpperInvariantLookupNormalizer().NormalizeEmail(email)
    };
}
