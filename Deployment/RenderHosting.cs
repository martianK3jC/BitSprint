using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.HttpsPolicy;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Npgsql;

namespace BitSprint.Deployment;

internal static class RenderHosting
{
    public static bool IsEnabled(IConfiguration configuration) =>
        configuration.GetValue<bool>("RenderHosting:Enabled");

    public static void AddServices(IServiceCollection services)
    {
        services.AddOptions<ForwardedHeadersOptions>().Configure<IConfiguration>((options, configuration) =>
        {
            if (!IsEnabled(configuration))
            {
                return;
            }

            options.ForwardedHeaders = ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = 1;
            options.KnownProxies.Clear();
            options.KnownIPNetworks.Clear();

            var networks = configuration.GetSection("RenderHosting:TrustedNetworks").Get<string[]>() ?? [];
            foreach (var network in networks)
            {
                if (!System.Net.IPNetwork.TryParse(network, out var parsed) || parsed.PrefixLength == 0)
                {
                    throw new InvalidOperationException("RenderHosting requires a valid, restricted proxy network.");
                }

                options.KnownIPNetworks.Add(parsed);
            }

            if (options.KnownIPNetworks.Count == 0)
            {
                throw new InvalidOperationException("RenderHosting requires at least one trusted proxy network.");
            }
        });

        services.AddOptions<HttpsRedirectionOptions>().Configure<IConfiguration>((options, configuration) =>
        {
            if (IsEnabled(configuration))
            {
                options.HttpsPort = 443;
            }
        });
        services.AddOptions<AntiforgeryOptions>().Configure<IConfiguration>((options, configuration) =>
        {
            if (IsEnabled(configuration))
            {
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            }
        });

        foreach (var scheme in new[]
        {
            IdentityConstants.ApplicationScheme,
            IdentityConstants.TwoFactorUserIdScheme,
            IdentityConstants.TwoFactorRememberMeScheme,
        })
        {
            services.AddOptions<CookieAuthenticationOptions>(scheme)
                .Configure<IConfiguration>((options, configuration) =>
                {
                    if (IsEnabled(configuration))
                    {
                        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                    }
                });
        }
    }

    public static void Configure(WebApplication app)
    {
        if (!app.Services.GetRequiredService<ControlledDemo>().Enabled)
        {
            throw new InvalidOperationException("RenderHosting requires controlled demo mode.");
        }

        ValidateAllowedHosts(app.Configuration["AllowedHosts"]);

        var port = app.Configuration.GetValue<int?>("PORT") ?? 10000;
        if (port is < 1 or > 65535)
        {
            throw new InvalidOperationException("Render PORT must be a valid TCP port.");
        }

        app.Urls.Add($"http://0.0.0.0:{port}");
        app.UseForwardedHeaders();
        app.MapGet("/healthz", CheckDatabaseAsync).AllowAnonymous();
    }

    private static void ValidateAllowedHosts(string? value)
    {
        var hosts = (value ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (hosts.Length == 0 || hosts.Any(host => host.Contains('*') || host.Any(char.IsWhiteSpace)))
        {
            throw new InvalidOperationException("RenderHosting requires explicit non-wildcard AllowedHosts.");
        }
    }

    private static async Task<IResult> CheckDatabaseAsync(NpgsqlDataSource source, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await using var command = source.CreateCommand("SELECT 1");
            await command.ExecuteScalarAsync(timeout.Token);
            return Results.Text("Ready");
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            return Results.Text("Unavailable", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
