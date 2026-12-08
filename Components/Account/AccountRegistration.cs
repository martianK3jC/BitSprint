using BitSprint.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BitSprint.Components.Account;

internal sealed class AccountRegistration(
    UserManager<ApplicationUser> users,
    IServiceScopeFactory scopeFactory,
    ProductionAccountPolicy policy,
    IHttpContextAccessor contextAccessor)
{
    private const string ConflictMessage =
        "Could not register with those details. If you already registered, you can resend your confirmation email.";
    private const string RetryMessage =
        "Error: We couldn't confirm that registration went through. Try again later or use Resend email confirmation.";

    public async Task<(ApplicationUser? User, string? Message)> CreateAsync(
        string? email, string userName, string password)
    {
        var context = contextAccessor.HttpContext;
        var usernamePasswordOnly = policy.CanUseUsernamePassword(context);
        var conflictMessage = usernamePasswordOnly
            ? "Error: Could not register with those details. Try a different username, or log in if you already have an account."
            : ConflictMessage;
        var retryMessage = usernamePasswordOnly
            ? "Error: We couldn't confirm that registration went through. Try signing in, or try again later."
            : RetryMessage;
        if (!policy.CanRegister(context))
        {
            return (null, conflictMessage);
        }

        var user = new ApplicationUser { UserName = userName };
        if (usernamePasswordOnly)
        {
            user.Email = user.Id + CandidatePasswordAccount.EmailSuffix;
        }
        else
        {
            if (email is null || !AccountEmailAddress.TryParseBareMailbox(email, out var mailbox))
            {
                return (null, "Error: Enter a valid email address without a display name or surrounding spaces.");
            }

            if (!policy.CanDeliver(mailbox.Address))
            {
                return (null, conflictMessage);
            }

            user.Email = mailbox.Address;
        }

        try
        {
            // Identity checks both normalized identifiers before inserting. The database
            // indexes decide which request wins if two claims pass those checks together.
            var result = await users.CreateAsync(user, password);
            if (result.Succeeded)
            {
                return (user, null);
            }

            if (result.Errors.Any(error => error.Code is
                nameof(IdentityErrorDescriber.DuplicateEmail) or nameof(IdentityErrorDescriber.DuplicateUserName)))
            {
                return (null, conflictMessage);
            }

            return (null, string.Join(" ", result.Errors.Select(error => error.Description)));
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
            {
                SqlState: PostgresErrorCodes.UniqueViolation,
                SchemaName: PostgresIdentityDbContext.Schema,
                TableName: "AspNetUsers",
                ConstraintName: "EmailIndex" or "UserNameIndex"
            })
        {
            return (null, conflictMessage);
        }
        catch (Exception exception) when (exception is DbUpdateException or NpgsqlException)
        {
            // A failed response can follow a commit. Query by this attempt's new ID
            // in a fresh scope so an added entity in the failed context cannot be mistaken for a saved row.
            var saved = await FindSavedAttemptAsync(user);
            return saved is null ? (null, retryMessage) : (saved, null);
        }
    }

    private async Task<ApplicationUser?> FindSavedAttemptAsync(ApplicationUser attempt)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var freshUsers = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        try
        {
            var saved = await freshUsers.FindByIdAsync(attempt.Id);
            return saved is { EmailConfirmed: false }
                && saved.Email == attempt.Email
                && saved.UserName == attempt.UserName
                ? saved
                : null;
        }
        catch (NpgsqlException)
        {
            return null;
        }
    }
}
