using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace BitSprint.Deployment;

internal static class DemoKeyRing
{
    private const string ApplicationName = "BitSprint.Render.ControlledDemo";

    public static void AddServices(IServiceCollection services)
    {
        services.AddDataProtection();
        services.AddOptions<DataProtectionOptions>().Configure<IConfiguration>((options, configuration) =>
        {
            if (GetDirectory(configuration) is not null)
            {
                options.ApplicationDiscriminator = ApplicationName;
            }
        });
        services.AddOptions<KeyManagementOptions>().Configure<IConfiguration, ILoggerFactory>(
            (options, configuration, loggerFactory) =>
            {
                if (GetDirectory(configuration) is { } directory)
                {
                    options.XmlRepository = new FileSystemXmlRepository(directory, loggerFactory);
                    options.AutoGenerateKeys = false;
                }
            });
    }

    public static void Verify(WebApplication app)
    {
        if (GetDirectory(app.Configuration) is null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (!app.Services.GetRequiredService<IKeyManager>().GetAllKeys()
                .Any(key => !key.IsRevoked && key.ActivationDate <= now && key.ExpirationDate > now))
        {
            throw new InvalidOperationException("The controlled-demo Data Protection key ring needs an active key.");
        }

        app.Services.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("BitSprint.Demo.Startup").Protect("ready");
    }

    public static void Create(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new InvalidOperationException("Generate the demo key ring in a private directory on a Unix host.");
        }

        if (Directory.Exists(path))
        {
            throw new InvalidOperationException("Choose a new private directory for the demo key ring.");
        }

        var directory = Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.UserExecute);
        using var services = new ServiceCollection().AddDataProtection()
            .PersistKeysToFileSystem(directory).Services.BuildServiceProvider();
        var now = DateTimeOffset.UtcNow;
        services.GetRequiredService<IKeyManager>().CreateNewKey(now, now.AddDays(30));
    }

    private static DirectoryInfo? GetDirectory(IConfiguration configuration)
    {
        var path = configuration["ControlledDemo:KeyRingDirectory"];
        if (!configuration.GetValue<bool>("ControlledDemo:Enabled") || string.IsNullOrWhiteSpace(path))
        {
            if (RenderHosting.IsEnabled(configuration))
            {
                throw new InvalidOperationException("RenderHosting requires a controlled-demo key ring directory.");
            }
            return null;
        }

        return new DirectoryInfo(path);
    }
}
