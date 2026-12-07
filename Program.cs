using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using BitSprint.Components;
using BitSprint.Components.Account;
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

builder.Services.AddSingleton<IEmailSender<ApplicationUser>, MailpitEmailSender>();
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

// Configure the HTTP request pipeline.
app.UseExceptionHandler("/Error", createScopeForErrors: true);
if (!app.Environment.IsDevelopment())
{
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

// Add additional endpoints required by the Identity /Account Razor components.
app.MapAdditionalIdentityEndpoints();

app.Run();

public partial class Program { }
