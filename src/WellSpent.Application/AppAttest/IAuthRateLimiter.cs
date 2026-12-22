using System.Security.Cryptography;
using System.Text;

namespace WellSpent.Application.AppAttest;

/// <summary>Per-client limits on sensitive auth actions. Throws TooManyRequestsException over the limit.</summary>
public interface IAuthRateLimiter
{
    void Hit(string bucket, string clientKey, int limit, TimeSpan window);
}

/// <summary>Register and login limits (#121): tighter without a verified App Attest assertion.</summary>
public static class AuthRateLimits
{
    public static void Apply(IAuthRateLimiter limiter, string action, string clientIp, bool attested)
    {
        var (limit, window) = (action, attested) switch
        {
            ("register", true) => (10, TimeSpan.FromHours(1)),
            ("register", false) => (3, TimeSpan.FromDays(1)),
            ("login", true) => (30, TimeSpan.FromHours(1)),
            _ => (10, TimeSpan.FromHours(1)),
        };
        limiter.Hit($"{action}:{(attested ? "attested" : "unattested")}", clientIp, limit, window);
    }

    /// <summary>Forgot-password and reset limits, per IP and per hashed address; counted before any account lookup so a 429 reveals nothing.</summary>
    public static void ApplyPasswordReset(IAuthRateLimiter limiter, string action, string clientIp, string email)
    {
        limiter.Hit($"{action}:ip", clientIp, 20, TimeSpan.FromHours(1));
        var emailKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email)))[..16];
        limiter.Hit($"{action}:email", emailKey, 10, TimeSpan.FromDays(1));
    }

    /// <summary>Resend-verification limits, per IP and per address. Counted before any account lookup, so a 429 never reveals whether an address has an account.</summary>
    public static void ApplyResend(IAuthRateLimiter limiter, string clientIp, string email)
    {
        limiter.Hit("resend:ip", clientIp, 10, TimeSpan.FromHours(1));
        // Hashed so the limiter's warning log never carries an email address.
        var emailKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email)))[..16];
        limiter.Hit("resend:email", emailKey, 5, TimeSpan.FromDays(1));
    }
}
