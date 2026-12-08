using System.Security.Claims;
using BitSprint.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BitSprint.Components.Account;

internal sealed class AccountEmailChange(UserManager<ApplicationUser> users, IServiceScopeFactory scopes)
{
    internal const string InvalidLink = "Error: This email change link is invalid or expired.";
    internal const string Unavailable = "Error: That email address is unavailable.";
    internal const string Retry = "Error: We couldn't confirm the email change. Check your current email in Manage Email before trying again.";

    internal static bool IsValidAddress(string? email) =>
        email is { Length: > 0 and <= 256 } && !email.Any(char.IsControl)
        && !CandidatePasswordAccount.IsTemporary(email) && AccountEmailAddress.TryParseBareMailbox(email, out _);

    internal async Task<(ApplicationUser? User, string? Error)> ConfirmAsync(
        ClaimsPrincipal principal, string email, string token)
    {
        ApplicationUser? user = null;
        string? originalStamp = null;
        try
        {
            user = await users.GetUserAsync(principal);
            if (user is null || CandidatePasswordAccount.IsTemporary(user.Email)
                || users.NormalizeEmail(email) == users.NormalizeEmail(user.Email))
            {
                return (null, InvalidLink);
            }

            if (await users.FindByEmailAsync(email) is not null)
            {
                return (null, Unavailable);
            }

            originalStamp = user.SecurityStamp;
            var result = await users.ChangeEmailAsync(user, email, token);
            if (result.Succeeded)
            {
                return (user, null);
            }

            return (null, result.Errors.FirstOrDefault()?.Code switch
            {
                nameof(IdentityErrorDescriber.InvalidToken) => InvalidLink,
                nameof(IdentityErrorDescriber.DuplicateEmail) => Unavailable,
                _ => Retry,
            });
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation, SchemaName: PostgresIdentityDbContext.Schema,
            TableName: "AspNetUsers", ConstraintName: "EmailIndex",
        })
        {
            return (null, Unavailable);
        }
        catch (Exception exception) when (exception is DbUpdateException or NpgsqlException)
        {
            if (user?.SecurityStamp is { } attemptStamp && attemptStamp != originalStamp && user.Email == email)
            {
                await using var scope = scopes.CreateAsyncScope();
                try
                {
                    var freshUsers = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                    var saved = await freshUsers.FindByIdAsync(user.Id);
                    if (saved is { EmailConfirmed: true } && saved.SecurityStamp == attemptStamp
                        && saved.Email == email && saved.NormalizedEmail == users.NormalizeEmail(email))
                    {
                        return (saved, null);
                    }
                }
                catch (NpgsqlException)
                {
                    return (null, Retry);
                }
            }
            return (null, Retry);
        }
    }
}
