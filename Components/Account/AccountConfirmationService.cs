using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using BitSprint.Data;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;

namespace BitSprint.Components.Account;

internal sealed class AccountConfirmationService(
    UserManager<ApplicationUser> userManager,
    IEmailSender<ApplicationUser> emailSender,
    ConfirmationSendCooldown confirmationCooldown,
    IDataProtectionProvider dataProtectionProvider,
    AccountEmailLinks accountEmailLinks)
{
    private static readonly TimeSpan ResendTokenLifetime = TimeSpan.FromMinutes(30);
    private readonly ITimeLimitedDataProtector _resendProtector = dataProtectionProvider
        .CreateProtector("BitSprint.RegisterConfirmationResend.v1")
        .ToTimeLimitedDataProtector();

    public string ProtectResendSubject(string userId) =>
        _resendProtector.Protect(userId, ResendTokenLifetime);

    public bool TryUnprotectResendSubject(string? token, out string userId)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            userId = string.Empty;
            return false;
        }

        try
        {
            userId = _resendProtector.Unprotect(token);
            return !string.IsNullOrWhiteSpace(userId);
        }
        catch (CryptographicException)
        {
            userId = string.Empty;
            return false;
        }
    }

    public async Task TrySendNeutralResendAsync(ApplicationUser? user, NavigationManager navigation)
    {
        if (user is null || user.EmailConfirmed || await userManager.GetEmailAsync(user) is not { Length: > 0 } storedEmail
            || CandidatePasswordAccount.IsTemporary(storedEmail))
        {
            return;
        }

        var userId = await userManager.GetUserIdAsync(user);
        var code = await userManager.GenerateEmailConfirmationTokenAsync(user);
        code = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(code));
        var callbackUrl = accountEmailLinks.ConfirmationLink(navigation, userId, code);

        if (!confirmationCooldown.TryBeginAttempt(user))
        {
            return;
        }

        try
        {
            await emailSender.SendConfirmationLinkAsync(user, storedEmail, HtmlEncoder.Default.Encode(callbackUrl));
        }
        catch (InvalidOperationException)
        {
            // Delivery failures keep the same public response and consume the reservation.
        }
    }
}
