using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace BitSprint.Components.Account;

internal static class PublicAccountRateLimit
{
    internal static void Configure(RateLimiterOptions options)
    {
        options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        {
            if (HttpMethods.IsPost(context.Request.Method))
            {
                var path = context.Request.Path.Value?.TrimEnd('/');
                if (string.Equals(path, "/Account/Register", StringComparison.OrdinalIgnoreCase))
                    return Budget("register", 20);
                if (string.Equals(path, "/Account/Login", StringComparison.OrdinalIgnoreCase))
                    return Budget("login", 60);
            }

            return RateLimitPartition.GetNoLimiter("other");
        });
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.OnRejected = async (context, cancellationToken) =>
        {
            var response = context.HttpContext.Response;
            response.Headers.CacheControl = "no-store";
            if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry))
            {
                response.Headers.RetryAfter = Math.Max(1, Math.Ceiling(retry.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            }

            await response.WriteAsync("Too many account requests. Please try again shortly.", cancellationToken);
        };
    }

    // Render's edge is trusted for HTTPS, not for caller-supplied client IP headers.
    private static RateLimitPartition<string> Budget(string route, int limit) =>
        RateLimitPartition.GetFixedWindowLimiter(route, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = limit,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
}
