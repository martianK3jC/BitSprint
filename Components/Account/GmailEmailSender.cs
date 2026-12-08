using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BitSprint.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using MimeKit;

namespace BitSprint.Components.Account;

internal sealed class DisabledAccountEmailSender : IEmailSender<ApplicationUser>
{
    public Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink) =>
        throw new InvalidOperationException("Account email delivery is disabled for this environment.");

    public Task SendPasswordResetLinkAsync(ApplicationUser user, string email, string resetLink) =>
        throw new InvalidOperationException("Account email delivery is disabled for this environment.");

    public Task SendPasswordResetCodeAsync(ApplicationUser user, string email, string resetCode) =>
        throw new InvalidOperationException("Account email delivery is disabled for this environment.");
}

internal sealed class DisabledGmailTransportHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Production email delivery is disabled pending independent review and explicit transport activation approval.");
}

internal static class GmailTransportPolicy
{
    // Both primary handlers use the same outbound destination guard and logging policy.
    internal static IHttpClientBuilder ConfigureClient(IHttpClientBuilder client, Func<IServiceProvider, HttpMessageHandler> primaryFactory) =>
        client.RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(primaryFactory)
            .AddHttpMessageHandler(() => new DestinationGuard());

    internal static HttpClientHandler CreatePrimaryHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false
        // Leave certificate validation at the framework default.
    };

    internal static HttpMessageHandler CreateRestrictedHandler(HttpMessageHandler primaryHandler) =>
        new DestinationGuard { InnerHandler = primaryHandler };

    internal sealed class DestinationGuard : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri;
            if (uri is null || !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps
                || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0
                || !(string.Equals(uri.IdnHost, "oauth2.googleapis.com", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(uri.IdnHost, "gmail.googleapis.com", StringComparison.OrdinalIgnoreCase))
                || (request.Headers.Host is { } host
                    && !string.Equals(host, uri.IdnHost, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(host, uri.IdnHost + ":443", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("Gmail transport destination is not approved.");
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}

internal sealed class GmailEmailSender : IEmailSender<ApplicationUser>, IDisposable
{
    internal const string HttpClientName = "Gmail";

    private const int MaxBurstTokens = 10;
    private const int MaxResponseBytes = 16 * 1024;
    private static readonly TimeSpan TokenReplenishInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan OperationDeadline = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromHours(24);

    private static readonly Uri TokenEndpoint = new("https://oauth2.googleapis.com/token");
    private static readonly Uri SendEndpoint = new("https://gmail.googleapis.com/gmail/v1/users/me/messages/send");
    private static readonly HashSet<string> QuotaErrorReasons = new(StringComparer.OrdinalIgnoreCase)
    {
        "rateLimitExceeded",
        "userRateLimitExceeded",
        "dailyLimitExceeded",
        "quotaExceeded"
    };

    private readonly IHttpClientFactory httpClientFactory;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<GmailEmailSender> logger;
    private readonly string senderAddress;
    private readonly string clientId;
    private readonly string clientSecret;
    private readonly string refreshToken;
    private readonly Uri publicOrigin;
    private readonly ProductionAccountPolicy accountPolicy;

    private readonly SemaphoreSlim refreshGate = new(1, 1);
    private readonly object stateLock = new();
    private string? cachedAccessToken;
    private DateTimeOffset accessTokenRefreshAfter = DateTimeOffset.MinValue;

    private int availableTokens = MaxBurstTokens;
    private DateTimeOffset lastTokenReplenishUtc;
    private DateTimeOffset providerPausedUntil = DateTimeOffset.MinValue;
    private DateTimeOffset refreshPausedUntil = DateTimeOffset.MinValue;
    private int consecutiveProviderBackoffs;
    private int consecutiveRefreshBackoffs;

    public GmailEmailSender(
        IConfiguration configuration,
        IHttpClientFactory httpClientFactory,
        TimeProvider timeProvider,
        ILogger<GmailEmailSender> logger,
        ProductionAccountPolicy accountPolicy)
    {
        this.httpClientFactory = httpClientFactory;
        this.timeProvider = timeProvider;
        this.logger = logger;
        this.accountPolicy = accountPolicy;
        lastTokenReplenishUtc = timeProvider.GetUtcNow();

        var errors = new List<string>();

        var configuredOrigin = configuration["AccountEmail:PublicOrigin"]?.Trim();
        if (!AccountEmailLinks.TryParsePublicOrigin(configuredOrigin, out var parsedOrigin))
        {
            errors.Add("AccountEmail:PublicOrigin must be an explicit absolute HTTPS origin without credentials, path, port, query or fragment.");
        }
        publicOrigin = parsedOrigin!;

        var configuredSender = configuration["Gmail:SenderAddress"]?.Trim();
        if (string.IsNullOrWhiteSpace(configuredSender)
            || !AccountEmailAddress.TryParseBareMailbox(configuredSender, out var parsedSender))
        {
            errors.Add("Gmail:SenderAddress must be a valid bare email address.");
            senderAddress = string.Empty;
        }
        else
        {
            senderAddress = parsedSender.Address;
        }

        clientId = RequireNonEmpty(configuration, "Gmail:ClientId", errors);
        clientSecret = RequireNonEmpty(configuration, "Gmail:ClientSecret", errors);
        refreshToken = RequireNonEmpty(configuration, "Gmail:RefreshToken", errors);

        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Invalid production email configuration: " + string.Join(" ", errors));
        }
    }

    public Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink)
    {
        var link = ValidateAndDecodeLink(confirmationLink, out var uri,
            "/Account/ConfirmEmail", "/Account/ConfirmEmailChange");
        var label = string.Equals(uri.AbsolutePath, "/Account/ConfirmEmailChange", StringComparison.Ordinal)
            ? "Confirm your new email address"
            : "Confirm your account";
        return SendHtmlAsync(email, "Confirm your BitSprint account",
            $"<p><a href=\"{HtmlEncoder.Default.Encode(link)}\">{label}</a></p>");
    }

    public Task SendPasswordResetLinkAsync(ApplicationUser user, string email, string resetLink)
    {
        var link = ValidateAndDecodeLink(resetLink, out _, "/Account/ResetPassword");
        return SendHtmlAsync(email, "Reset your BitSprint password",
            $"<p><a href=\"{HtmlEncoder.Default.Encode(link)}\">Reset your password</a></p>");
    }

    public Task SendPasswordResetCodeAsync(ApplicationUser user, string email, string resetCode)
    {
        if (string.IsNullOrWhiteSpace(resetCode))
        {
            throw DeliveryFailed();
        }

        return SendHtmlAsync(email, "Reset your BitSprint password",
            $"<p>Your password reset code is {HtmlEncoder.Default.Encode(WebUtility.HtmlDecode(resetCode))}.</p>");
    }

    private string ValidateAndDecodeLink(string encodedLink, out Uri validatedUri, params string[] allowedPaths)
    {
        var link = WebUtility.HtmlDecode(encodedLink);
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0
            || uri.Fragment.Length != 0
            || !string.Equals(uri.IdnHost, publicOrigin.IdnHost, StringComparison.OrdinalIgnoreCase)
            || !allowedPaths.Contains(uri.AbsolutePath, StringComparer.Ordinal))
        {
            throw DeliveryFailed();
        }

        validatedUri = uri;
        return link;
    }

    private async Task SendHtmlAsync(string email, string subject, string html)
    {
        if (!AccountEmailAddress.TryParseBareMailbox(email, out var recipient)
            || !accountPolicy.CanDeliver(recipient.Address))
        {
            throw DeliveryFailed();
        }

        EnsureAdmitted();

        var rawMime = BuildBase64UrlMime(recipient.Address, subject, html);
        using var deadlineCts = new CancellationTokenSource(OperationDeadline, timeProvider);
        var cancellationToken = deadlineCts.Token;

        var accessToken = await GetAccessTokenAsync(cancellationToken);

        try
        {
            using var client = httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, SendEndpoint)
            {
                Content = JsonContent.Create(new { raw = rawMime })
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                InvalidateAccessToken(accessToken);
                logger.LogWarning("Gmail send rejected with HTTP 401.");
                throw DeliveryFailed();
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                PauseProvider(response);
                logger.LogWarning("Gmail send throttled with HTTP 429.");
                throw DeliveryFailed();
            }

            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                var body = await ReadBoundedStringAsync(response.Content, MaxResponseBytes, cancellationToken);
                if (IsQuotaForbidden(body))
                {
                    PauseProvider(response);
                    logger.LogWarning("Gmail send paused due to HTTP 403 quota limit.");
                }
                else
                {
                    logger.LogWarning("Gmail send rejected with HTTP 403 permission or configuration error.");
                }
                throw DeliveryFailed();
            }

            if ((int)response.StatusCode >= 500)
            {
                logger.LogWarning("Gmail send outcome uncertain due to HTTP {StatusCode}.", (int)response.StatusCode);
                throw DeliveryFailed();
            }

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Gmail send rejected with HTTP {StatusCode}.", (int)response.StatusCode);
                throw DeliveryFailed();
            }

            var ackBody = await ReadBoundedStringAsync(response.Content, MaxResponseBytes, cancellationToken);
            using var document = JsonDocument.Parse(ackBody);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("id", out var idElement)
                || idElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(ReadProviderString(idElement)))
            {
                logger.LogWarning("Gmail send outcome uncertain due to malformed acknowledgement.");
                throw DeliveryFailed();
            }

            lock (stateLock)
            {
                consecutiveProviderBackoffs = 0;
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (FormatException)
        {
            InvalidateAccessToken(accessToken);
            logger.LogWarning("Gmail send failed due to invalid authorization or response format.");
            throw DeliveryFailed();
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            logger.LogWarning("Gmail send outcome uncertain ({ErrorType}).", exception.GetType().Name);
            throw DeliveryFailed();
        }
    }

    private void EnsureAdmitted()
    {
        var now = timeProvider.GetUtcNow();
        lock (stateLock)
        {
            if (now < providerPausedUntil)
            {
                logger.LogWarning("Gmail send suppressed while provider pause is active.");
                throw DeliveryFailed();
            }

            if (now > lastTokenReplenishUtc)
            {
                var elapsed = now - lastTokenReplenishUtc;
                var replenished = (int)(elapsed / TokenReplenishInterval);
                if (replenished > 0)
                {
                    availableTokens = Math.Min(MaxBurstTokens, availableTokens + replenished);
                    lastTokenReplenishUtc = availableTokens == MaxBurstTokens
                        ? now
                        : lastTokenReplenishUtc + TimeSpan.FromTicks(TokenReplenishInterval.Ticks * replenished);
                }
            }

            if (availableTokens <= 0)
            {
                logger.LogWarning("Gmail send rejected because local admission budget is exhausted.");
                throw DeliveryFailed();
            }

            availableTokens--;
        }
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (TryGetValidCachedToken(out var token))
        {
            return token;
        }

        try
        {
            await refreshGate.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Gmail OAuth token refresh timed out waiting for refresh gate.");
            throw DeliveryFailed();
        }

        try
        {
            if (TryGetValidCachedToken(out token))
            {
                return token;
            }

            var now = timeProvider.GetUtcNow();
            lock (stateLock)
            {
                if (now < refreshPausedUntil)
                {
                    logger.LogWarning("Gmail OAuth token refresh suppressed during backoff.");
                    throw DeliveryFailed();
                }
            }

            var client = httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["client_id"] = clientId,
                    ["client_secret"] = clientSecret,
                    ["refresh_token"] = refreshToken
                })
            };

            try
            {
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    var errorBody = await ReadBoundedStringAsync(response.Content, MaxResponseBytes, cancellationToken);
                    var isInvalidGrant = IsInvalidGrant(errorBody);
                    PauseRefresh();
                    logger.LogWarning(
                        isInvalidGrant
                            ? "Gmail OAuth token refresh rejected with invalid_grant (HTTP {StatusCode})."
                            : "Gmail OAuth token refresh failed with HTTP {StatusCode}.",
                        (int)response.StatusCode);
                    throw DeliveryFailed();
                }

                var body = await ReadBoundedStringAsync(response.Content, MaxResponseBytes, cancellationToken);
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty("access_token", out var tokenElement)
                    || tokenElement.ValueKind != JsonValueKind.String
                    || ReadProviderString(tokenElement) is not { } newToken
                    || !IsValidBearerToken(newToken)
                    || !document.RootElement.TryGetProperty("expires_in", out var expiresElement)
                    || expiresElement.ValueKind != JsonValueKind.Number
                    || !expiresElement.TryGetInt32(out var expiresInSeconds)
                    || expiresInSeconds <= 0)
                {
                    PauseRefresh();
                    logger.LogWarning("Gmail OAuth token refresh returned an invalid token payload.");
                    throw DeliveryFailed();
                }

                var earlyWindowSeconds = Math.Min(120, Math.Max(1, expiresInSeconds / 2));
                var refreshAfter = timeProvider.GetUtcNow().AddSeconds(Math.Max(1, expiresInSeconds - earlyWindowSeconds));

                lock (stateLock)
                {
                    cachedAccessToken = newToken;
                    accessTokenRefreshAfter = refreshAfter;
                    consecutiveRefreshBackoffs = 0;
                    refreshPausedUntil = DateTimeOffset.MinValue;
                }

                if (accountPolicy.CandidateGmailEnabled)
                {
                    logger.LogInformation("Gmail OAuth token refreshed. Provider lifetime: {LifetimeSeconds} seconds.", expiresInSeconds);
                }

                return newToken;
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or JsonException or IOException or FormatException)
            {
                PauseRefresh();
                logger.LogWarning("Gmail OAuth token refresh failed ({ErrorType}).", exception.GetType().Name);
                throw DeliveryFailed();
            }
        }
        finally
        {
            refreshGate.Release();
        }
    }

    // RFC 6750 b64token: one or more ASCII token characters, then optional '=' padding.
    private static bool IsValidBearerToken(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        var hasTokenCharacter = false;
        var paddingStarted = false;
        foreach (var character in token)
        {
            if (character == '=')
            {
                if (!hasTokenCharacter)
                {
                    return false;
                }

                paddingStarted = true;
                continue;
            }

            if (paddingStarted || !(char.IsAsciiLetterOrDigit(character)
                || character is '-' or '.' or '_' or '~' or '+' or '/'))
            {
                return false;
            }

            hasTokenCharacter = true;
        }

        return hasTokenCharacter;
    }

    private bool TryGetValidCachedToken(out string token)
    {
        var now = timeProvider.GetUtcNow();
        lock (stateLock)
        {
            if (cachedAccessToken is not null && now < accessTokenRefreshAfter)
            {
                token = cachedAccessToken;
                return true;
            }
        }

        token = string.Empty;
        return false;
    }

    private void InvalidateAccessToken(string rejectedToken)
    {
        lock (stateLock)
        {
            if (string.Equals(cachedAccessToken, rejectedToken, StringComparison.Ordinal))
            {
                cachedAccessToken = null;
                accessTokenRefreshAfter = DateTimeOffset.MinValue;
            }
        }
    }

    private void PauseProvider(HttpResponseMessage response)
    {
        var now = timeProvider.GetUtcNow();
        var retryAfter = TryGetRetryAfterDelay(response, now);
        lock (stateLock)
        {
            var delay = retryAfter ?? ComputeBackoff(consecutiveProviderBackoffs++);
            var until = now + delay;
            if (until > providerPausedUntil)
            {
                providerPausedUntil = until;
            }
        }
    }

    private void PauseRefresh()
    {
        var now = timeProvider.GetUtcNow();
        lock (stateLock)
        {
            var delay = ComputeBackoff(consecutiveRefreshBackoffs++);
            var until = now + delay;
            if (until > refreshPausedUntil)
            {
                refreshPausedUntil = until;
            }
        }
    }

    private static TimeSpan ComputeBackoff(int exponent)
    {
        var factor = 1 << Math.Min(exponent, 6);
        var delay = TimeSpan.FromTicks(InitialBackoff.Ticks * factor);
        return delay > MaxBackoff ? MaxBackoff : delay;
    }

    private static TimeSpan? TryGetRetryAfterDelay(HttpResponseMessage response, DateTimeOffset now)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter is null)
        {
            return null;
        }

        TimeSpan? candidate = retryAfter.Delta ?? (retryAfter.Date.HasValue ? retryAfter.Date.Value - now : null);
        if (candidate is null || candidate <= TimeSpan.Zero)
        {
            return null;
        }

        return candidate > MaxRetryAfter ? MaxRetryAfter : candidate;
    }

    private static bool IsQuotaForbidden(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("error", out var errorElement)
                || errorElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (errorElement.TryGetProperty("errors", out var errorsElement)
                && errorsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in errorsElement.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object
                        && item.TryGetProperty("reason", out var reasonElement)
                        && reasonElement.ValueKind == JsonValueKind.String
                        && QuotaErrorReasons.Contains(ReadProviderString(reasonElement) ?? string.Empty))
                    {
                        return true;
                    }
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    private static bool IsInvalidGrant(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var errorElement)
                && errorElement.ValueKind == JsonValueKind.String
                && string.Equals(ReadProviderString(errorElement), "invalid_grant", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ReadProviderString(JsonElement element)
    {
        try
        {
            return element.GetString();
        }
        catch (InvalidOperationException)
        {
            // Even a JSON string can contain an undecodable escaped surrogate.
            return null;
        }
    }

    private static async Task<string> ReadBoundedStringAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[maxBytes];
        var totalRead = 0;
        while (totalRead < maxBytes)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, maxBytes - totalRead), cancellationToken);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        return Encoding.UTF8.GetString(buffer, 0, totalRead);
    }

    private string BuildBase64UrlMime(string recipientAddress, string subject, string html)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(string.Empty, senderAddress));
        message.To.Add(new MailboxAddress(string.Empty, recipientAddress));
        message.Subject = subject;
        message.Body = new TextPart("html") { Text = html };

        using var stream = new MemoryStream();
        message.WriteTo(stream);
        return WebEncoders.Base64UrlEncode(stream.ToArray());
    }

    private static string RequireNonEmpty(IConfiguration configuration, string key, List<string> errors)
    {
        var value = configuration[key]?.Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add($"{key} is required.");
            return string.Empty;
        }

        return value;
    }

    private static InvalidOperationException DeliveryFailed() =>
        new("Could not send account email.");

    public void Dispose() => refreshGate.Dispose();
}
