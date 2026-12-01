using System.Text.RegularExpressions;

namespace MyMascada.WebAPI.OAuth;

/// <summary>Which redirect URIs a self-registered connector may use.</summary>
public static partial class ConnectorRedirectUris
{
    /// <summary>Claude's hosted apps (web, desktop, mobile) finish sign-in here.</summary>
    public const string ClaudeCallback = "https://claude.ai/api/mcp/auth_callback";

    public static bool IsAllowed(string uri) =>
        string.Equals(uri, ClaudeCallback, StringComparison.Ordinal) || TryParseLoopback(uri, out _);

    /// <summary>
    /// A loopback redirect for an app running on the user's computer, such as Claude Code
    /// (http://localhost:{port}/callback) or OpenBot (http://127.0.0.1:{port}/mcp-auth): http, host
    /// localhost or 127.0.0.1, an explicit port, and a plain path of one or more segments, exactly as
    /// written, with no query, fragment or user info. RFC 8252 section 7.3 leaves the path to the
    /// app; only a program on the user's own computer can receive the code.
    /// </summary>
    public static bool TryParseLoopback(string value, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed) ||
            parsed.Scheme != Uri.UriSchemeHttp ||
            parsed.Host is not ("localhost" or "127.0.0.1") ||
            parsed.IsDefaultPort ||
            parsed.AbsolutePath.Length > MaxPathLength ||
            !PlainPath().IsMatch(parsed.AbsolutePath) ||
            parsed.Query.Length > 0 || parsed.Fragment.Length > 0 || parsed.UserInfo.Length > 0 ||
            // Reject anything the parser would normalise, such as "http://LOCALHOST:5000/callback"
            // or "http://localhost:5000/a/../callback".
            !string.Equals(value, $"http://{parsed.Host}:{parsed.Port}{parsed.AbsolutePath}", StringComparison.Ordinal))
            return false;

        uri = parsed;
        return true;
    }

    /// <summary>Keeps authorization requests well inside the stored request-query limit.</summary>
    private const int MaxPathLength = 128;

    /// <summary>"/segment" up to four segments, unreserved characters only, no dot segments.</summary>
    [GeneratedRegex(@"^(/(?!\.{1,2}(/|$))[A-Za-z0-9._~-]+){1,4}$")]
    private static partial Regex PlainPath();
}
