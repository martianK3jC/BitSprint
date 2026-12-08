using System.Security.Claims;
using BitSprint.Data;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;

namespace BitSprint.Components.Account;

internal sealed class CandidatePasswordAccount(ProductionAccountPolicy policy, IHttpContextAccessor accessor)
    : IUserConfirmation<ApplicationUser>
{
    internal const string EmailSuffix = "@candidate-login.invalid";

    private sealed record PasswordAttempt(string UserId);

    internal static bool IsTemporary(string? email) => email?.EndsWith(EmailSuffix, StringComparison.OrdinalIgnoreCase) == true;

    internal static async Task<bool> ValidateFormAsync(IAntiforgery antiforgery, HttpContext context)
    {
        if (context.RequestServices.GetRequiredService<ProductionAccountPolicy>().PublicPasswordEnabled
            && !context.RequestServices.GetRequiredService<AccountEmailLinks>().IsApprovedOrigin(context.Request.Headers.Origin))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return false;
        }

        try
        {
            await antiforgery.ValidateRequestAsync(context);
            return true;
        }
        catch (AntiforgeryValidationException)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return false;
        }
    }

    public Task<bool> IsConfirmedAsync(UserManager<ApplicationUser> manager, ApplicationUser user) =>
        IsTemporary(user.Email)
            ? Task.FromResult(policy.CanUseUsernamePassword(accessor.HttpContext)
                && accessor.HttpContext?.Features.Get<PasswordAttempt>()?.UserId == user.Id)
            : manager.IsEmailConfirmedAsync(user);

    internal static async Task<SignInResult> SignInAsync(
        SignInManager<ApplicationUser> manager, HttpContext context, ApplicationUser user, string password, bool rememberMe)
    {
        context.Features.Set(new PasswordAttempt(user.Id));
        try
        {
            var policy = context.RequestServices.GetRequiredService<ProductionAccountPolicy>();
            return await manager.PasswordSignInAsync(user, password, rememberMe,
                lockoutOnFailure: policy.PublicPasswordEnabled || IsTemporary(user.Email));
        }
        finally
        {
            context.Features.Set<PasswordAttempt>(null);
        }
    }

    internal static void ConfigureCookie(CookieAuthenticationOptions options)
    {
        var validate = options.Events.OnValidatePrincipal;
        options.Events.OnValidatePrincipal = async context =>
        {
            if (IsTemporary(context.Principal?.FindFirstValue(ClaimTypes.Email))
                && !context.HttpContext.RequestServices.GetRequiredService<ProductionAccountPolicy>().UsernamePasswordEnabled)
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
                return;
            }

            await validate(context);
        };
    }
}
