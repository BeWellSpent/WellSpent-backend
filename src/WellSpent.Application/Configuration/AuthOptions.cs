namespace WellSpent.Application.Configuration;

/// <summary>
/// The slice of Infrastructure's AppConfig that Application-layer handlers
/// need, exposed via <c>IOptions&lt;AuthOptions&gt;</c> so Application never
/// depends on Infrastructure's config-loading mechanism directly — populated
/// from AppConfig in the Api composition root (Program.cs).
/// </summary>
public sealed class AuthOptions
{
    public string FrontendUrl { get; set; } = "";
    public string ResendFromEmail { get; set; } = "";
    public bool CaptchaEnforcementEnabled { get; set; }

    /// <summary>Off (dev only): addresses are marked verified instead of emailed a link.</summary>
    public bool EmailVerificationEnabled { get; set; } = true;
    public string EncryptionKey { get; set; } = "";

    /// <summary>Off until the iOS build that understands the own_transfer flow has shipped: an older build cannot decode it.</summary>
    public bool OwnTransferPairingEnabled { get; set; }
}
