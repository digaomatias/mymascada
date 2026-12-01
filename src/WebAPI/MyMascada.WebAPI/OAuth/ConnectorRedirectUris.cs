namespace MyMascada.WebAPI.OAuth;

/// <summary>Which redirect URIs a self-registered connector may use.</summary>
public static class ConnectorRedirectUris
{
    /// <summary>Claude's hosted apps (web, desktop, mobile) finish sign-in here.</summary>
    public const string ClaudeCallback = "https://claude.ai/api/mcp/auth_callback";

    public static bool IsAllowed(string uri) =>
        string.Equals(uri, ClaudeCallback, StringComparison.Ordinal) || TryParseLoopback(uri, out _);

    /// <summary>
    /// http://localhost:{port}/callback or http://127.0.0.1:{port}/callback exactly as written, with
    /// no query, fragment or user info (Claude Code's loopback redirect).
    /// </summary>
    public static bool TryParseLoopback(string value, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed) ||
            parsed.Scheme != Uri.UriSchemeHttp ||
            parsed.Host is not ("localhost" or "127.0.0.1") ||
            parsed.IsDefaultPort ||
            parsed.AbsolutePath != "/callback" ||
            parsed.Query.Length > 0 || parsed.Fragment.Length > 0 || parsed.UserInfo.Length > 0 ||
            // Reject anything the parser would normalise, such as "http://LOCALHOST:5000/callback".
            !string.Equals(value, $"http://{parsed.Host}:{parsed.Port}/callback", StringComparison.Ordinal))
            return false;

        uri = parsed;
        return true;
    }
}
