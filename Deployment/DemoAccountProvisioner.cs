using System.Text;
using System.Text.RegularExpressions;
using BitSprint.Components.Account;
using BitSprint.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BitSprint.Deployment;

internal sealed partial class DemoAccountProvisioner(UserManager<ApplicationUser> users)
{
    public async Task<IdentityResult> CreateAsync(string email, string alias, string password)
    {
        if (email.Length > 256 || !AccountEmailAddress.TryParseBareMailbox(email, out var mailbox)
            || !mailbox.Host.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase)
            || !AliasPattern().IsMatch(alias))
        {
            return IdentityResult.Failed(new IdentityError { Code = "InvalidDemoIdentity" });
        }

        // Save the password hash and the operator-confirmed flag in the same Identity insert.
        return await users.CreateAsync(new ApplicationUser
        {
            Email = mailbox.Address,
            UserName = alias,
            EmailConfirmed = true,
        }, password);
    }

    public static async Task<int> RunLocalAsync(WebApplication app, string[] arguments)
    {
        if (arguments.Length != 3 || !app.Environment.IsProduction()
            || !app.Services.GetRequiredService<ControlledDemo>().Enabled
            || RenderHosting.IsEnabled(app.Configuration) || Console.IsInputRedirected)
        {
            Console.Error.WriteLine("Use --provision-demo-user <synthetic-email> <alias> from a local terminal with controlled demo mode enabled.");
            return 2;
        }

        Console.Error.Write("New demo password: ");
        var password = ReadPassword();
        Console.Error.WriteLine();

        await using var scope = app.Services.CreateAsyncScope();
        try
        {
            var result = await scope.ServiceProvider.GetRequiredService<DemoAccountProvisioner>()
                .CreateAsync(arguments[1], arguments[2], password);
            if (result.Succeeded)
            {
                Console.WriteLine("Confirmed demo account created.");
                return 0;
            }

            Console.Error.WriteLine("Demo account was rejected. Check its synthetic email, alias, and password policy.");
        }
        catch (Exception exception) when (exception is DbUpdateException or NpgsqlException)
        {
            Console.Error.WriteLine("The account could not be verified. Check the demo target before retrying.");
        }

        return 1;
    }

    private static string ReadPassword()
    {
        var password = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                return password.ToString();
            }

            if (key.Key == ConsoleKey.Backspace && password.Length > 0)
            {
                password.Length--;
            }
            else if (!char.IsControl(key.KeyChar))
            {
                password.Append(key.KeyChar);
            }
        }
    }

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]{2,23}\z", RegexOptions.CultureInvariant)]
    private static partial Regex AliasPattern();
}
