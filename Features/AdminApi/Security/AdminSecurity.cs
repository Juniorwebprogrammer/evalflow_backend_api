using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using evalflow_backend_api.Features.AdminApi.Contract;
using evalflow_backend_api.Features.AdminApi.Http;

namespace evalflow_backend_api.Features.AdminApi.Security;

/// <summary>
/// The second lock of the Admin API (contract §15). Besides the Vexxen token (who you are), the server's admin key
/// (ADMIN_API_KEY, header X-Admin-Key) and request limits. It's checked after the token: without a valid one nothing
/// is learnt about the key. Without ADMIN_API_KEY everything can be read and nothing changed; a key shorter than 32
/// characters closes the API (500). Limits are in memory: each instance counts its own.
/// </summary>
public class AdminSecurity(IConfiguration configuration, ILogger<AdminSecurity> logger, TimeProvider? time = null)
{
    public const string KeyHeader = "X-Admin-Key";
    public const string KeySetting = "ADMIN_API_KEY";
    public const int MinKeyLength = 32;

    public static readonly (int Limit, TimeSpan Window) Reads = (600, TimeSpan.FromMinutes(1));
    public static readonly (int Limit, TimeSpan Window) Writes = (60, TimeSpan.FromMinutes(1));
    public static readonly (int Limit, TimeSpan Window) Deletes = (20, TimeSpan.FromMinutes(1));
    public static readonly (int Limit, TimeSpan Window) Failures = (20, TimeSpan.FromMinutes(5));

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, (int Count, DateTimeOffset ResetAt)> _windows = new();

    /// <summary>The response that rejects the request, or null if it can go on.</summary>
    public IResult? Check(HttpContext http, string sub)
    {
        var method = http.Request.Method;
        var reading = HttpMethods.IsGet(method) || HttpMethods.IsHead(method);
        var expected = configuration[KeySetting]?.Trim();

        if (string.IsNullOrEmpty(expected))
        {
            if (!reading)
                return Problem(http, StatusCodes.Status403Forbidden, AdminProblemCodes.AdminKeyNotConfigured,
                    "The server has no ADMIN_API_KEY: it doesn't accept changes until it's set");
        }
        else
        {
            if (expected.Length < MinKeyLength)
            {
                logger.LogError("[admin-api] ADMIN_API_KEY needs at least {Length} characters", MinKeyLength);
                return Problem(http, StatusCodes.Status500InternalServerError, AdminProblemCodes.Internal, null);
            }
            var given = http.Request.Headers[KeyHeader].ToString();
            if (given.Length == 0)
                return KeyFailure(http, AdminProblemCodes.AdminKeyRequired, "The admin key is missing (X-Admin-Key header)");
            if (!SameSecret(given, expected))
            {
                logger.LogWarning("[admin-api] {RequestId} invalid admin key from {Ip}", AdminRequestId.Get(http), ClientIp(http));
                return KeyFailure(http, AdminProblemCodes.AdminKeyInvalid, "The admin key is not correct");
            }
        }

        var retryAfter = reading ? Hit($"read:{sub}", Reads) : Hit($"write:{sub}", Writes);
        if (retryAfter is null && HttpMethods.IsDelete(method)) retryAfter = Hit($"delete:{sub}", Deletes);
        return retryAfter is { } seconds ? TooMany(http, seconds) : null;
    }

    /// <summary>A token or key failure, counted by IP: the seconds to wait once over the limit, or null.</summary>
    public int? CountFailure(HttpContext http) => Hit($"fail:{ClientIp(http)}", Failures);

    private IResult KeyFailure(HttpContext http, string code, string detail) =>
        CountFailure(http) is { } retryAfter ? TooMany(http, retryAfter) : Problem(http, StatusCodes.Status403Forbidden, code, detail);

    private static IResult TooMany(HttpContext http, int retryAfter)
    {
        http.Response.Headers.RetryAfter = retryAfter.ToString();
        return Problem(http, StatusCodes.Status429TooManyRequests, AdminProblemCodes.RateLimited, $"Too many requests: wait {retryAfter} s");
    }

    private static IResult Problem(HttpContext http, int status, string code, string? detail) =>
        AdminProblem.Result(http, status, code, detail);

    private int? Hit(string key, (int Limit, TimeSpan Window) rule)
    {
        var now = _time.GetUtcNow();
        // So it doesn't grow forever: expired windows go when there are many.
        if (_windows.Count > 5_000)
        {
            foreach (var old in _windows.Where(w => w.Value.ResetAt <= now).Select(w => w.Key).ToList()) _windows.TryRemove(old, out _);
        }
        var window = _windows.AddOrUpdate(key, _ => (1, now + rule.Window),
            (_, current) => current.ResetAt <= now ? (1, now + rule.Window) : (current.Count + 1, current.ResetAt));
        return window.Count > rule.Limit ? (int)Math.Ceiling((window.ResetAt - now).TotalSeconds) : null;
    }

    // In constant time and without giving away the length.
    private static bool SameSecret(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(a)), SHA256.HashData(Encoding.UTF8.GetBytes(b)));

    /// <summary>The address the proxy added last (on Koyeb, the client's) or, without a proxy, the connection's.</summary>
    public static string ClientIp(HttpContext http)
    {
        var forwarded = http.Request.Headers["X-Forwarded-For"].ToString().Split(',').LastOrDefault()?.Trim();
        return !string.IsNullOrEmpty(forwarded) ? forwarded : http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }
}
