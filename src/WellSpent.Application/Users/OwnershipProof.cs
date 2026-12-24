namespace WellSpent.Application.Users;

/// <summary>What a caller offers to prove they own the account: a password, or a fresh Apple or Google sign-in. Send one.</summary>
public sealed record OwnershipProof(string? CurrentPassword, string? AppleIdentityToken, string? GoogleCode, string? GoogleCodeVerifier = null, string? AppleNonce = null);
