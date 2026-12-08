using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WellSpent.Domain.Abstractions;
using WellSpent.Domain.Entities;
using WellSpent.Domain.Exceptions;

namespace WellSpent.Application.AppAttest;

public sealed class AppAttestService(
    IAppAttestRepository repo,
    AppAttestVerifier verifier,
    IOptions<AppAttestOptions> options,
    ILogger<AppAttestService> logger)
{
    public async Task<AppAttestChallengeResult> CreateAppAttestChallenge(CancellationToken ct)
    {
        var challenge = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var expiresAt = DateTime.UtcNow.Add(Lifetime);
        await repo.CreateChallengeAsync(challenge, expiresAt, ct);
        return new AppAttestChallengeResult(challenge, expiresAt);
    }

    public async Task RegisterAppAttestKey(string keyId, string attestation, string challenge, CancellationToken ct)
    {
        if (!await repo.ConsumeChallengeAsync(challenge, DateTime.UtcNow, ct))
        {
            logger.LogWarning("app_attest.register_key.challenge_rejected key_id={KeyId}", keyId);
            throw new AppValidationException("challenge expired or already used");
        }

        AttestedKey attested;
        try
        {
            attested = verifier.VerifyAttestation(
                Convert.FromBase64String(attestation),
                SHA256.HashData(Encoding.UTF8.GetBytes(challenge)),
                Convert.FromBase64String(keyId),
                options.Value.AppId);
        }
        catch (Exception ex) when (ex is AppAttestVerificationException or FormatException or CryptographicException)
        {
            logger.LogWarning("app_attest.register_key.invalid key_id={KeyId} reason={Reason}", keyId, ex.Message);
            throw new AppValidationException("couldn't verify this device");
        }

        if (attested.Environment == AppAttestVerifier.Development && !options.Value.AllowDevelopment)
        {
            logger.LogWarning("app_attest.register_key.development_rejected key_id={KeyId}", keyId);
            throw new AppValidationException("couldn't verify this device");
        }

        await repo.SaveKeyAsync(new AppAttestKey
        {
            KeyId = keyId,
            PublicKey = attested.PublicKey,
            SignCount = 0,
            Environment = attested.Environment,
        }, ct);
        logger.LogInformation("app_attest.register_key.success key_id={KeyId} environment={Environment}", keyId, attested.Environment);
    }

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    
}

public sealed record AppAttestChallengeResult(string Challenge, DateTime ExpiresAt);

/// <summary>Verifies a key's attestation once per install and stores its public key.</summary>
