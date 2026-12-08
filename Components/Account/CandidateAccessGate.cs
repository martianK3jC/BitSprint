using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.RateLimiting;
using BitSprint.Components.Information;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;

namespace BitSprint.Components.Account;

internal sealed class CandidateAccessGate(
    ProductionAccountPolicy policy,
    AccountEmailLinks links,
    IDataProtectionProvider protection,
    IAntiforgery antiforgery) : IDisposable
{
    internal const string Path = "/_candidate/access";
    internal const string Cookie = "__Host-BitSprint.Candidate";
    internal const string Purpose = "BitSprint.CandidateAccess.v1";
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(2);

    private readonly ITimeLimitedDataProtector protector = protection.CreateProtector(Purpose).ToTimeLimitedDataProtector();
    private readonly FixedWindowRateLimiter attempts = new(new FixedWindowRateLimiterOptions
    {
        PermitLimit = 10,
        Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0,
        AutoReplenishment = true
    });

    internal sealed class Admission
    {
        internal static readonly Admission Granted = new();
        private Admission() { }
    }

    public async Task InvokeAsync(HttpContext context, Func<Task> next)
    {
        if (context.Request.Path.Equals(Path) && !context.WebSockets.IsWebSocketRequest)
        {
            await AccessAsync(context);
            return;
        }

        var publicRead = PublicInformation.IsReadRequest(context);
        if (publicRead && context.Request.Path.Value is "/privacy" or "/terms")
        {
            await next();
            return;
        }

        if (!HasAccess(context.Request))
        {
            if (publicRead && context.Request.Path.Value == "/")
            {
                await PublicInformation.Render(context, "/").ExecuteAsync(context);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.Headers.CacheControl = "no-store";
            return;
        }

        context.Features.Set(Admission.Granted);
        await next();
    }

    internal static byte[] Digest(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));

    private bool HasAccess(HttpRequest request)
    {
        if (!request.Cookies.TryGetValue(Cookie, out var value) || value.Length > 1024)
        {
            return false;
        }

        try
        {
            return CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(protector.Unprotect(value)), policy.CandidateSecretDigest);
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            return false;
        }
    }

    private async Task AccessAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers.ContentSecurityPolicy = "default-src 'none'; form-action 'self'; frame-ancestors 'none'";
        response.Headers["Referrer-Policy"] = "same-origin";
        if (HttpMethods.IsGet(request.Method))
        {
            var tokens = antiforgery.GetAndStoreTokens(context);
            response.ContentType = "text/html; charset=utf-8";
            await response.WriteAsync($"""
                <!doctype html><html lang="en"><meta charset="utf-8"><title>Candidate access</title>
                <main><h1>Candidate access</h1><form method="post" action="{Path}">
                <input type="hidden" name="{HtmlEncoder.Default.Encode(tokens.FormFieldName)}" value="{HtmlEncoder.Default.Encode(tokens.RequestToken!)}">
                <label>Tester access code <input name="code" type="password" autocomplete="off" maxlength="256" required></label>
                <button type="submit">Continue</button></form></main></html>
                """);
            return;
        }

        if (!HttpMethods.IsPost(request.Method))
        {
            response.Headers.Allow = "GET, POST";
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        if (!links.IsApprovedOrigin(request.Headers.Origin)
            || request.Headers.TryGetValue("Sec-Fetch-Site", out var site) && site != "same-origin"
            || !request.HasFormContentType || request.ContentLength is > 8192)
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using var attempt = attempts.AttemptAcquire();
        if (!attempt.IsAcquired)
        {
            response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
        {
            bodyLimit.MaxRequestBodySize = 8192;
        }

        try
        {
            await antiforgery.ValidateRequestAsync(context);
            var form = await request.ReadFormAsync(context.RequestAborted);
            if (form.TryGetValue("code", out var code) && code.Count == 1 && code[0] is { Length: <= 256 } secret
                && CryptographicOperations.FixedTimeEquals(Digest(secret), policy.CandidateSecretDigest))
            {
                response.Cookies.Append(Cookie,
                    protector.Protect(Convert.ToHexString(policy.CandidateSecretDigest), SessionLifetime),
                    new CookieOptions
                    {
                        Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax,
                        Path = "/", MaxAge = SessionLifetime, IsEssential = true
                    });
                response.StatusCode = StatusCodes.Status303SeeOther;
                response.Headers.Location = "/";
                return;
            }
        }
        catch (Exception error) when (error is AntiforgeryValidationException or InvalidDataException)
        {
            // Malformed forms and invalid antiforgery proofs use the same denial as a wrong code.
        }

        response.StatusCode = StatusCodes.Status403Forbidden;
    }

    public void Dispose() => attempts.Dispose();
}
