using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace RxSuite.Api.Common;

/// <summary>
/// The shop and tracking pages are open to anyone (BRD 8.12), so each caller (IP address) is limited:
/// 60 requests a minute, enough for a person and too few for a script flooding the order inbox.
/// </summary>
internal static class RateLimits
{
    public const string Public = "public";

    /// <summary>BR-INT-2: the public API, per tenant, at the rate of the tenant's plan (carried in the access token).</summary>
    public const string PublicApi = "public-api";

    public static IServiceCollection AddPublicRateLimits(this IServiceCollection services) =>
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            // Tell the caller when to come back (a fixed window reports the time left in it).
            options.OnRejected = (context, _) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait))
                    context.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                return ValueTask.CompletedTask;
            };
            options.AddPolicy(Public, context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            options.AddPolicy(PublicApi, context =>
            {
                var tenant = context.User.FindFirstValue(TokenClaims.TenantId);
                var rate = int.TryParse(context.User.FindFirstValue(TokenClaims.ApiRate), NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) ? r : 10;
                return tenant is null
                    ? RateLimitPartition.GetFixedWindowLimiter("anon:" + (context.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })
                    : RateLimitPartition.GetFixedWindowLimiter("tenant:" + tenant,
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = rate, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
            });
        });
}
