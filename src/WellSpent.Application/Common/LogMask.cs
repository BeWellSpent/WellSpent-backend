namespace WellSpent.Application.Common;

/// <summary>Shortens personal data before it reaches a log line (#161): enough to tell two values apart, not enough to reuse them.</summary>
public static class LogMask
{
    /// <summary>"jane@example.com" becomes "j***@example.com".</summary>
    public static string Email(string? email)
    {
        if (string.IsNullOrEmpty(email))
        {
            return "";
        }
        var at = email.LastIndexOf('@');
        return at <= 0 ? "***" : $"{email[0]}***{email[at..]}";
    }

    /// <summary>Masks the invite token in "/rest/v1/invite-tokens/{token}", which is a credential carried in the path.</summary>
    public static string RequestPath(string path)
    {
        const string marker = "/invite-tokens/";
        var i = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (i < 0)
        {
            return path;
        }
        var start = i + marker.Length;
        var end = path.IndexOf('/', start);
        end = end < 0 ? path.Length : end;
        return path[..start] + Token(path[start..end]) + path[end..];
    }

    /// <summary>A device or invite token keeps only its last 6 characters.</summary>
    public static string Token(string? token) =>
        string.IsNullOrEmpty(token) ? "" : token.Length <= 6 ? "***" : $"...{token[^6..]}";
}
