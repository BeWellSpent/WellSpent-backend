using Microsoft.Extensions.Logging;
using WellSpent.Application.Abstractions;
using WellSpent.Domain.Entities;

namespace WellSpent.Application.Common;

/// <summary>Emails the 6-digit password-reset code; the caller owns generating, storing and hashing it.</summary>
public sealed class PasswordResetMailer(IEmailSender emailSender, ILogger<PasswordResetMailer> logger)
{
    public async Task SendAsync(User user, string code, CancellationToken ct)
    {
        var html = $"""
            <p>Use this code to reset your WellSpent password:</p>
            <p style="font-size:28px;letter-spacing:6px;font-weight:bold;">{code}</p>
            <p>It expires in 10 minutes. If you didn't ask for it, you can ignore this email; your password hasn't changed.</p>
            """;
        await emailSender.SendAsync(user.Email, "Your WellSpent password reset code", html, ct);
        logger.LogInformation("auth.password_reset.email_sent user_id={UserId}", user.Id);
    }
}
