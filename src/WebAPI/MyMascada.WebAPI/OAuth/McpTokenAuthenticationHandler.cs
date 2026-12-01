using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Common.Security;
using OpenIddict.Abstractions;
using OpenIddict.Validation.AspNetCore;

namespace MyMascada.WebAPI.OAuth;

public sealed class McpTokenAuthenticationOptions : AuthenticationSchemeOptions
{
    /// <summary>Accept the web app's own sign-in JWT on /mcp (local tools and tests).</summary>
    public bool AllowWebTokens { get; set; }

    /// <summary>Accept access tokens issued by the connector OAuth server.</summary>
    public bool AllowConnectorTokens { get; set; }
}

/// <summary>
/// Authenticates /mcp callers with either a connector access token (OpenIddict) or, when allowed,
/// a web sign-in JWT, and stamps the resulting identity with which kind it was. The stamp is added
/// here, after validation, so a caller cannot supply it.
/// </summary>
public sealed class McpTokenAuthenticationHandler : AuthenticationHandler<McpTokenAuthenticationOptions>
{
    public const string KindClaim = "mm_mcp_token";
    public const string ConnectorKind = "connector";
    public const string WebKind = "web";

    public McpTokenAuthenticationHandler(IOptionsMonitor<McpTokenAuthenticationOptions> options,
        ILoggerFactory logger, UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        // Authentication scheme names are case-insensitive (RFC 9110 section 11.1).
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return AuthenticateResult.NoResult();

        // A signed web JWT has three dot-separated parts; connector tokens are encrypted (five parts).
        var isWebShaped = header.AsSpan(7).Count('.') == 2;
        var (scheme, kind) = isWebShaped && Options.AllowWebTokens
            ? (JwtBearerDefaults.AuthenticationScheme, WebKind)
            : Options.AllowConnectorTokens
                ? (OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme, ConnectorKind)
                : (null, null);
        if (scheme is null)
            return AuthenticateResult.Fail("This kind of token is not accepted here.");

        var result = await Context.AuthenticateAsync(scheme);
        if (!result.Succeeded || result.Principal is null)
            return result.None ? AuthenticateResult.NoResult() : AuthenticateResult.Fail(result.Failure ?? new("Invalid token."));

        // Connector tokens are long-lived grants: refuse them as soon as the account is deleted or
        // locked, or its password changes (new credential version), even before revocation lands.
        if (kind == ConnectorKind)
        {
            var users = Context.RequestServices.GetRequiredService<IUserRepository>();
            var user = Guid.TryParse(result.Principal.FindFirstValue(OpenIddictConstants.Claims.Subject), out var userId)
                ? await users.GetByIdAsync(userId)
                : null;
            if (!McpOAuth.IsEligible(user) ||
                result.Principal.FindFirstValue(CredentialVersion.ClaimType) != CredentialVersion.Of(user!.SecurityStamp))
                return AuthenticateResult.Fail("The grant is no longer valid.");
        }

        var principal = result.Principal.Clone();
        var marker = new ClaimsIdentity([new Claim(KindClaim, kind!)], authenticationType: null);
        principal.AddIdentity(marker);
        return AuthenticateResult.Success(new AuthenticationTicket(principal, result.Properties, Scheme.Name));
    }
}
