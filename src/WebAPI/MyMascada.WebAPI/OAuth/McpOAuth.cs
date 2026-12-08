using System.Security.Claims;
using OpenIddict.Abstractions;

namespace MyMascada.WebAPI.OAuth;

/// <summary>
/// Names and settings shared by the OAuth server that lets MCP clients such as Claude connect.
/// </summary>
public static class McpOAuth
{
    public const string ReadScope = "mcp:read";
    public const string WriteScope = "mcp:write";

    /// <summary>Scopes a connector may be granted. Refresh tokens need offline_access.</summary>
    public static readonly string[] GrantableScopes =
        [ReadScope, WriteScope, OpenIddictConstants.Scopes.OfflineAccess];

    public const string TokenScheme = "MyMascadaMcpToken";

    /// <summary>How long a refresh token works; a grant left unused for longer must sign in again.</summary>
    public static readonly TimeSpan RefreshTokenLifetime = TimeSpan.FromDays(30);

    public const string AuthorizePath = "oauth/authorize";
    public const string TokenPath = "oauth/token";
    public const string RevokePath = "oauth/revoke";
    public const string RegisterPath = "oauth/register";

    /// <summary>
    /// Whether the caller may use /mcp at all: a web sign-in token (when allowed), or a connector
    /// token holding mcp:read. Callers without the kind stamp added by
    /// <see cref="McpTokenAuthenticationHandler"/> are refused.
    /// </summary>
    public static bool MayConnect(ClaimsPrincipal principal) => Kind(principal) switch
    {
        McpTokenAuthenticationHandler.WebKind => true,
        McpTokenAuthenticationHandler.ConnectorKind => principal.HasScope(ReadScope),
        _ => false
    };

    /// <summary>
    /// Whether the caller may use a tool. Tools explicitly marked read-only need mcp:read; every other
    /// tool, including any without a read-only annotation, needs mcp:write.
    /// </summary>
    public static bool MayUseTool(ClaimsPrincipal principal, bool? readOnlyHint) => Kind(principal) switch
    {
        McpTokenAuthenticationHandler.WebKind => true,
        McpTokenAuthenticationHandler.ConnectorKind => readOnlyHint == true
            ? principal.HasScope(ReadScope)
            : principal.HasScope(WriteScope),
        _ => false
    };

    /// <summary>A user who may hold or use a connector grant: exists, not deleted, not locked out.</summary>
    public static bool IsEligible(MyMascada.Domain.Entities.User? user) =>
        user is { IsDeleted: false } && (user.LockoutEnd is null || user.LockoutEnd <= DateTimeOffset.UtcNow);

    private static string? Kind(ClaimsPrincipal principal)
    {
        var kinds = principal.FindAll(McpTokenAuthenticationHandler.KindClaim).Select(c => c.Value).Distinct().ToList();
        return kinds.Count == 1 ? kinds[0] : null;
    }
}

/// <summary>Resolved public URLs for the OAuth server and the MCP resource.</summary>
public sealed record McpOAuthUrls(Uri Issuer, Uri Resource, Uri Frontend)
{
    public static McpOAuthUrls From(IConfiguration configuration, IHostEnvironment environment)
    {
        var local = environment.IsDevelopment() || environment.IsEnvironment("Testing");
        string Required(string key, string localDefault)
        {
            var value = configuration[key];
            if (!string.IsNullOrWhiteSpace(value))
                return value;
            // Outside local runs a missing URL would send users to localhost: fail at startup instead.
            return local ? localDefault : throw new InvalidOperationException($"{key} must be set to publish the MCP OAuth server.");
        }

        var api = Required("App:ApiBaseUrl", "http://localhost:5126");
        var frontend = Required("App:FrontendUrl", "http://localhost:3000");

        var issuer = new Uri(api.TrimEnd('/') + "/", UriKind.Absolute);
        return new McpOAuthUrls(issuer, new Uri(issuer, "mcp"), new Uri(frontend.TrimEnd('/') + "/", UriKind.Absolute));
    }

    /// <summary>
    /// The issuer exactly as OpenIddict publishes it (with the trailing slash), so the protected-resource
    /// metadata names the same authorization server identifier that the server metadata reports.
    /// </summary>
    public string IssuerString => Issuer.AbsoluteUri;

    public string ResourceString => Resource.AbsoluteUri;
}
