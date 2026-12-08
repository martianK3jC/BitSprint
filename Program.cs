using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Endpoints;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using BitSprint.Components;
using BitSprint.Components.Account;
using BitSprint.Components.Information;
using BitSprint.Data;
using BitSprint.Services;
using MudBlazor.Services;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddMudServices();

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<IdentityRedirectManager>();
builder.Services.AddScoped<AuthenticationStateProvider, IdentityRevalidatingAuthenticationStateProvider>();

builder.Services.AddAuthentication(options =>
    {
        options.DefaultScheme = IdentityConstants.ApplicationScheme;
        options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
    })
    .AddIdentityCookies();

builder.Services.AddSingleton(services =>
    PostgresConnection.CreateDataSource(services.GetRequiredService<IConfiguration>()));
builder.Services.AddDbContext<PostgresIdentityDbContext>((services, options) => options
    .UseNpgsql(services.GetRequiredService<NpgsqlDataSource>(), postgres =>
        postgres.MigrationsHistoryTable("__EFMigrationsHistory", PostgresIdentityDbContext.Schema))
    .EnableSensitiveDataLogging(false),
    optionsLifetime: ServiceLifetime.Singleton);
builder.Services.AddDbContextFactory<PostgresIdentityDbContext>();

builder.Services.AddIdentityCore<ApplicationUser>(options =>
    {
        options.SignIn.RequireConfirmedAccount = true;
        options.User.RequireUniqueEmail = true;
        options.Stores.SchemaVersion = IdentitySchemaVersions.Version3;
    })
    .AddEntityFrameworkStores<PostgresIdentityDbContext>()
    .AddSignInManager()
    .AddDefaultTokenProviders();

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddSingleton<IEmailSender<ApplicationUser>, MailpitEmailSender>();
}
else if (builder.Environment.IsProduction())
{
    GmailTransportPolicy.ConfigureClient(
        builder.Services.AddHttpClient(GmailEmailSender.HttpClientName),
        services => services.GetRequiredService<ProductionAccountPolicy>().CandidateGmailEnabled
            ? GmailTransportPolicy.CreatePrimaryHandler()
            : new DisabledGmailTransportHandler());
    builder.Services.AddSingleton<IEmailSender<ApplicationUser>, GmailEmailSender>();
}
else
{
    builder.Services.AddSingleton<IEmailSender<ApplicationUser>, DisabledAccountEmailSender>();
}
builder.Services.AddSingleton<AccountEmailLinks>();
builder.Services.AddSingleton<ProductionAccountPolicy>();
builder.Services.AddHttpContextAccessor();
if (builder.Environment.IsProduction())
{
    builder.Services.AddSingleton<CandidateAccessGate>();
    builder.Services.AddRateLimiter(PublicAccountRateLimit.Configure);
    builder.Services.AddScoped<IUserConfirmation<ApplicationUser>, CandidatePasswordAccount>();
    builder.Services.PostConfigure<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme, CandidatePasswordAccount.ConfigureCookie);
    foreach (var scheme in new[] { IdentityConstants.ApplicationScheme, IdentityConstants.ExternalScheme,
        IdentityConstants.TwoFactorRememberMeScheme, IdentityConstants.TwoFactorUserIdScheme })
    {
        builder.Services.Configure<CookieAuthenticationOptions>(scheme,
            options => options.Cookie.SecurePolicy = CookieSecurePolicy.Always);
    }
    builder.Services.Configure<AntiforgeryOptions>(options => options.Cookie.SecurePolicy = CookieSecurePolicy.Always);
    builder.Services.Configure<RazorComponentsServiceOptions>(options => options.TempDataCookie.SecurePolicy = CookieSecurePolicy.Always);
    IdentityKeyRing.AddProductionIdentityKeyRing(builder.Services, builder.Configuration);
}
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ConfirmationSendCooldown>();
builder.Services.AddScoped<AccountConfirmationService>();
builder.Services.AddScoped<AccountRegistration>();
builder.Services.AddScoped<AccountEmailChange>();
builder.Services.AddScoped<WorkItemService>();
builder.Services.AddScoped<TaskItemService>();
builder.Services.AddScoped<MilestoneService>();
builder.Services.AddScoped<DashboardService>();

var app = builder.Build();
// Validate configuration before serving requests. Creating the data source opens no connections.
_ = app.Services.GetRequiredService<NpgsqlDataSource>();
_ = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();

var accountEmailLinks = app.Services.GetRequiredService<AccountEmailLinks>();

var productionPolicy = app.Services.GetRequiredService<ProductionAccountPolicy>();
if (productionPolicy.IsProduction)
{
    IdentityKeyRing.Validate(app.Services, productionPolicy);

    if (productionPolicy.HttpsMode == "TrustedProxy")
    {
        var forwarding = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedProto,
            ForwardLimit = 1
        };
        forwarding.KnownProxies.Clear();
        forwarding.KnownIPNetworks.Clear();
        foreach (var proxy in productionPolicy.TrustedProxies)
        {
            forwarding.KnownProxies.Add(proxy);
        }
        app.UseForwardedHeaders(forwarding);
    }

    app.Use(async (context, next) =>
    {
        if (!accountEmailLinks.IsAllowedRequestHost(context.Request.Host))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (context.Request.Path.Equals("/healthz")
            && (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)))
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        if (productionPolicy.HttpsMode == "EdgeOnly")
        {
            // This mode requires an independently verified HTTPS-only edge and no direct backend access.
            context.Request.Scheme = "https";
        }

        if (!context.Request.IsHttps)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        await next();
    });
}

// Configure the HTTP request pipeline.
app.UseExceptionHandler("/Error", createScopeForErrors: true);
if (!app.Environment.IsDevelopment())
{
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
if (productionPolicy.IsProduction)
{
    if (productionPolicy.CandidateEnabled)
    {
        app.Use(app.Services.GetRequiredService<CandidateAccessGate>().InvokeAsync);
    }
    else if (!productionPolicy.PublicPasswordEnabled)
    {
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.Value?.TrimEnd('/').Equals("/Account/Register", StringComparison.OrdinalIgnoreCase) == true)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await next();
        });
    }

    if (productionPolicy.PublicPasswordEnabled)
    {
        app.UseRateLimiter();
    }
}
else
{
    app.UseHttpsRedirection();
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseRouting();

app.MapStaticAssets();
app.MapMethods("/privacy", [HttpMethods.Get, HttpMethods.Head], (HttpContext context) => PublicInformation.Render(context, "/privacy"));
app.MapMethods("/terms", [HttpMethods.Get, HttpMethods.Head], (HttpContext context) => PublicInformation.Render(context, "/terms"));
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

// Add additional endpoints required by the Identity /Account Razor components.
app.MapAdditionalIdentityEndpoints();

app.Run();

public partial class Program { }
