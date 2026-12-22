using Microsoft.AspNetCore.Http;

namespace WellSpent.Api;

/// <summary>Which per-IP limiter a request falls under; only the bare liveness probe is exempt.</summary>
internal static class RateLimitPolicy
{
    internal enum Kind { Exempt, Webhook, Default }

    // Plaid sends bursts per item, from few addresses: roomy enough for that, small enough to stop a flood.
    internal const int WebhookBurst = 60;
    internal const int WebhookPerSecond = 20;

    internal static Kind Classify(PathString path)
    {
        if (path == "/health") return Kind.Exempt;
        if (path.StartsWithSegments("/webhooks")) return Kind.Webhook;
        return Kind.Default;
    }
}
