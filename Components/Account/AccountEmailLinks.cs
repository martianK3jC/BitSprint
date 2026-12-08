using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;

namespace BitSprint.Components.Account;

internal sealed class AccountEmailLinks
{
    private readonly Uri? productionOrigin;

    public AccountEmailLinks(IHostEnvironment environment, IConfiguration configuration)
    {
        if (!environment.IsProduction())
        {
            return;
        }

        if (!TryParsePublicOrigin(configuration["AccountEmail:PublicOrigin"]?.Trim(), out var origin))
        {
            throw new InvalidOperationException("AccountEmail:PublicOrigin must be an explicit absolute HTTPS origin without credentials, path, port, query or fragment.");
        }

        productionOrigin = origin;
    }

    public bool IsAllowedRequestHost(HostString host) => productionOrigin is null
        || string.Equals(host.Value, productionOrigin.IdnHost, StringComparison.OrdinalIgnoreCase)
        || string.Equals(host.Value, productionOrigin.IdnHost + ":443", StringComparison.OrdinalIgnoreCase);

    internal bool IsApprovedOrigin(Microsoft.Extensions.Primitives.StringValues origin) =>
        origin.Count == 1 && productionOrigin is not null
        && string.Equals(origin[0], productionOrigin.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);

    public string ConfirmationLink(NavigationManager navigation, string userId, string code)
    {
        const string route = "Account/ConfirmEmail";
        var endpoint = productionOrigin is null
            ? navigation.ToAbsoluteUri(route)
            : new Uri(productionOrigin, "/" + route);

        return QueryHelpers.AddQueryString(endpoint.AbsoluteUri,
            new Dictionary<string, string?> { ["userId"] = userId, ["code"] = code });
    }

    public string PasswordResetLink(NavigationManager navigation, string code)
    {
        const string route = "Account/ResetPassword";
        var endpoint = productionOrigin is null
            ? navigation.ToAbsoluteUri(route)
            : new Uri(productionOrigin, "/" + route);

        return QueryHelpers.AddQueryString(endpoint.AbsoluteUri, "code", code);
    }

    public string EmailChangeLink(NavigationManager navigation, string userId, string email, string code)
    {
        const string route = "Account/ConfirmEmailChange";
        var endpoint = productionOrigin is null
            ? navigation.ToAbsoluteUri(route)
            : new Uri(productionOrigin, "/" + route);

        return QueryHelpers.AddQueryString(endpoint.AbsoluteUri,
            new Dictionary<string, string?> { ["userId"] = userId, ["email"] = email, ["code"] = code });
    }

    internal static bool TryParsePublicOrigin(string? value, out Uri? origin)
    {
        origin = null;
        if (string.IsNullOrWhiteSpace(value)
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0
            || uri.AbsolutePath != "/"
            || uri.Query.Length != 0
            || uri.Fragment.Length != 0
            || string.IsNullOrWhiteSpace(uri.IdnHost))
        {
            return false;
        }

        origin = uri;
        return true;
    }

}
