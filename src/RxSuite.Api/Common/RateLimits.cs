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

    public static IServiceCollection AddPublicRateLimits(this IServiceCollection services) =>
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(Public, context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });
}
