using System.Collections.Immutable;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Asp.Versioning;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Common.Security;
using MyMascada.Domain.Entities;
using MyMascada.WebAPI.Extensions;
using MyMascada.WebAPI.OAuth;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace MyMascada.WebAPI.Controllers;

/// <summary>
/// OAuth 2.1 protocol endpoints for MCP connectors such as Claude. OpenIddict validates each request
/// before it reaches these actions; the actions decide who the user is and what they granted.
/// </summary>
[ApiVersionNeutral]
[ApiExplorerSettings(IgnoreApi = true)]
[AllowAnonymous]
public sealed class OAuthController : Controller
{
    private const string InteractionParameter = "mm_interaction";

    private readonly IOpenIddictApplicationManager _applications;
    private readonly IOpenIddictAuthorizationManager _authorizations;
    private readonly ConsentInteractionStore _interactions;
    private readonly IUserRepository _users;
    private readonly McpOAuthUrls _urls;
    private readonly ILogger<OAuthController> _logger;

    public OAuthController(IOpenIddictApplicationManager applications, IOpenIddictAuthorizationManager authorizations,
        ConsentInteractionStore interactions, IUserRepository users, McpOAuthUrls urls, ILogger<OAuthController> logger)
    {
        _applications = applications;
        _authorizations = authorizations;
        _interactions = interactions;
        _users = users;
        _urls = urls;
        _logger = logger;
    }

    [HttpGet("~/" + McpOAuth.AuthorizePath)]
    [EnableRateLimiting(RateLimitingServiceExtensions.Policies.Authentication)]
    public async Task<IActionResult> Authorize(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";

        var request = HttpContext.GetOpenIddictServerRequest()
            ?? throw new InvalidOperationException("The OpenIddict server request is missing.");

        // OpenIddict has already rejected unknown clients, redirect URIs, scopes and resources (only the
        // MCP endpoint is registered), and requests without S256 PKCE. Tokens are always bound to /mcp.
        var handle = Request.Query[InteractionParameter].ToString();
        return string.IsNullOrEmpty(handle)
            ? await BeginConsentAsync(request, ct)
            : await CompleteConsentAsync(request, handle, ct);
    }

    private async Task<IActionResult> BeginConsentAsync(OpenIddictRequest request, CancellationToken ct)
    {
        var query = Request.QueryString.Value ?? string.Empty;
        if (query.Length > 8000)
            return Deny(Errors.InvalidRequest, "The authorization request is too long.");

        // Each client gets a handful of open consent requests; real users need one at a time.
        if (await _interactions.CountLiveAsync(request.ClientId!, ct) >= ConsentInteractionStore.MaxLivePerClient)
            return Deny(Errors.TemporarilyUnavailable, "Too many open sign-in requests for this app. Try again shortly.");

        var (handle, binding, expiresAt) = await _interactions.CreateAsync(request.ClientId!, query, request.GetScopes(), ct);

        // Binds the consent to this browser: the continuation must come back with this cookie,
        // so a consent link forwarded to someone else cannot finish the sign-in.
        Response.Cookies.Append(ConsentInteractionStore.BindingCookieName(handle), binding, new CookieOptions
        {
            HttpOnly = true,
            Secure = Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            MaxAge = ConsentInteractionStore.Lifetime,
            IsEssential = true
        });

        // The expiry (not secret) lets the page remember the request across sign-in for exactly as long as it lives.
        var consent = new Uri(_urls.Frontend, "oauth/consent?interaction=" + Uri.EscapeDataString(handle) +
            "&expires=" + new DateTimeOffset(expiresAt, TimeSpan.Zero).ToUnixTimeMilliseconds());
        return Redirect(consent.AbsoluteUri);
    }

    private async Task<IActionResult> CompleteConsentAsync(OpenIddictRequest request, string handle, CancellationToken ct)
    {
        var interaction = await _interactions.FindLiveAsync(handle, ct);
        var expectedQuery = interaction is null
            ? null
            : $"{interaction.RequestQuery}&{InteractionParameter}={Uri.EscapeDataString(handle)}";

        if (interaction is null || interaction.DecidedAt is null ||
            !string.Equals(Request.QueryString.Value, expectedQuery, StringComparison.Ordinal) ||
            !string.Equals(interaction.ClientId, request.ClientId, StringComparison.Ordinal) ||
            !ConsentInteractionStore.BindingMatches(interaction, Request.Cookies[ConsentInteractionStore.BindingCookieName(handle)]))
        {
            _logger.LogWarning("Rejected an OAuth consent continuation for client {ClientId}", request.ClientId);
            return Deny(Errors.InvalidRequest, "This sign-in request is no longer valid. Start again from the app.");
        }

        if (!await _interactions.ConsumeAsync(interaction, ct))
            return Deny(Errors.InvalidRequest, "This sign-in request was already used. Start again from the app.");

        Response.Cookies.Delete(ConsentInteractionStore.BindingCookieName(handle), new CookieOptions { Path = "/", Secure = Request.IsHttps });

        if (interaction.Approved != true)
            return Deny(Errors.AccessDenied, "The user declined access.");

        var user = interaction.UserId is { } userId ? await _users.GetByIdAsync(userId) : null;
        if (!IsEligible(user) || CredentialVersion.Of(user!.SecurityStamp) != interaction.CredentialVersion)
            return Deny(Errors.AccessDenied, "The account can no longer grant access.");

        var application = await _applications.FindByClientIdAsync(request.ClientId!, ct)
            ?? throw new InvalidOperationException("The client application is missing.");

        // Grant only what the user approved, plus offline_access so the client can refresh.
        var granted = (interaction.GrantedScopes ?? string.Empty)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Append(Scopes.OfflineAccess)
            .Distinct(StringComparer.Ordinal)
            .ToImmutableArray();

        var identity = BuildIdentity(user, granted);
        var authorization = await _authorizations.CreateAsync(
            identity: identity,
            subject: user.Id.ToString(),
            client: (await _applications.GetIdAsync(application, ct))!,
            type: AuthorizationTypes.Permanent,
            scopes: identity.GetScopes(),
            cancellationToken: ct);
        identity.SetAuthorizationId(await _authorizations.GetIdAsync(authorization, ct));

        _logger.LogInformation("User {UserId} connected client {ClientId} with scopes {Scopes}",
            user.Id, request.ClientId, string.Join(' ', granted));

        return SignIn(new ClaimsPrincipal(identity), OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    [HttpPost("~/" + McpOAuth.TokenPath)]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> Token(CancellationToken ct)
    {
        var request = HttpContext.GetOpenIddictServerRequest()
            ?? throw new InvalidOperationException("The OpenIddict server request is missing.");
        if (!request.IsAuthorizationCodeGrantType() && !request.IsRefreshTokenGrantType())
            return Deny(Errors.UnsupportedGrantType, "Only authorization_code and refresh_token are supported.");

        // OpenIddict has already validated the code or refresh token, the client, PKCE and the resource.
        var result = await HttpContext.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        var principal = result.Principal;
        var user = Guid.TryParse(principal?.GetClaim(Claims.Subject), out var userId)
            ? await _users.GetByIdAsync(userId)
            : null;

        // A password change or reset (new security stamp) ends every grant made before it.
        if (principal is null || !IsEligible(user) ||
            principal.GetClaim(CredentialVersion.ClaimType) != CredentialVersion.Of(user!.SecurityStamp))
            return Deny(Errors.InvalidGrant, "The grant is no longer valid. Connect the app again.");

        var identity = BuildIdentity(user, principal.GetScopes());
        identity.SetAuthorizationId(principal.GetAuthorizationId());
        return SignIn(new ClaimsPrincipal(identity), OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    /// <summary>
    /// RFC 7591 dynamic client registration, limited to public clients that redirect to Claude's
    /// hosted callback or to a loopback address (local apps such as Claude Code or OpenBot).
    /// </summary>
    [HttpPost("~/" + McpOAuth.RegisterPath)]
    [IgnoreAntiforgeryToken]
    [EnableRateLimiting(RateLimitingServiceExtensions.Policies.Authentication)]
    public async Task<IActionResult> Register([FromBody] ClientRegistrationRequest? body, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (body?.RedirectUris is not { Count: > 0 and <= 5 } redirects ||
            redirects.Any(uri => !ConnectorRedirectUris.IsAllowed(uri)))
            return RegistrationError("invalid_redirect_uri",
                $"redirect_uris must be {ConnectorRedirectUris.ClaudeCallback} or a loopback address such as http://localhost:<port>/callback.");

        var loopback = redirects.Select(uri => ConnectorRedirectUris.TryParseLoopback(uri, out _)).Distinct().ToList();
        if (loopback.Count != 1)
            return RegistrationError("invalid_redirect_uri", "Register hosted and loopback redirects as separate clients.");
        var isNative = loopback[0];

        if (body.TokenEndpointAuthMethod is not (null or ClientAuthenticationMethods.None))
            return RegistrationError("invalid_client_metadata", "Only public clients (token_endpoint_auth_method none) are supported.");
        if (body.GrantTypes?.Any(grant => grant is not (GrantTypes.AuthorizationCode or GrantTypes.RefreshToken)) == true)
            return RegistrationError("invalid_client_metadata", "Only authorization_code and refresh_token grants are supported.");
        if (body.ResponseTypes?.Any(type => type != ResponseTypes.Code) == true)
            return RegistrationError("invalid_client_metadata", "Only the code response type is supported.");

        var db = HttpContext.RequestServices.GetRequiredService<Infrastructure.Data.ApplicationDbContext>();
        if (!await ConnectorRegistrations.EnsureCapacityAsync(db, TimeSpan.FromMinutes(10), ct))
        {
            _logger.LogWarning("Refused a client registration: too many recent unused registrations");
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var clientName = SanitizeName(body.ClientName);
        var clientId = Base64UrlEncoder.Encode(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        var descriptor = new OpenIddictApplicationDescriptor
        {
            ClientId = clientId,
            ClientType = ClientTypes.Public,
            ApplicationType = isNative ? ApplicationTypes.Native : ApplicationTypes.Web,
            ConsentType = ConsentTypes.Explicit,
            DisplayName = clientName,
            Permissions =
            {
                Permissions.Endpoints.Authorization,
                Permissions.Endpoints.Token,
                Permissions.Endpoints.Revocation,
                Permissions.GrantTypes.AuthorizationCode,
                Permissions.GrantTypes.RefreshToken,
                Permissions.ResponseTypes.Code,
                Permissions.Prefixes.Scope + McpOAuth.ReadScope,
                Permissions.Prefixes.Scope + McpOAuth.WriteScope,
                Permissions.Prefixes.Scope + Scopes.OfflineAccess,
                Permissions.Prefixes.Resource + _urls.ResourceString
            },
            Requirements = { Requirements.Features.ProofKeyForCodeExchange }
        };
        descriptor.Properties[ConnectorRegistrations.RegisteredAtProperty] =
            JsonSerializer.SerializeToElement(DateTimeOffset.UtcNow);

        foreach (var uri in redirects)
        {
            descriptor.RedirectUris.Add(new Uri(uri));
            // Local apps such as Claude Code pick a new port for each sign-in. A port-less loopback URI on a native
            // client lets OpenIddict accept the same callback on any port (RFC 8252 section 7.3).
            if (isNative && ConnectorRedirectUris.TryParseLoopback(uri, out var parsed))
                descriptor.RedirectUris.Add(new Uri($"http://{parsed.Host}{parsed.AbsolutePath}"));
        }

        await _applications.CreateAsync(descriptor, ct);
        _logger.LogInformation("Registered connector client {ClientId} ({ClientName}, native={Native})",
            clientId, clientName, isNative);

        return StatusCode(StatusCodes.Status201Created, new ClientRegistrationResponse
        {
            ClientId = clientId,
            ClientIdIssuedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ClientName = clientName,
            RedirectUris = redirects,
            GrantTypes = [GrantTypes.AuthorizationCode, GrantTypes.RefreshToken],
            ResponseTypes = [ResponseTypes.Code],
            TokenEndpointAuthMethod = ClientAuthenticationMethods.None,
            Scope = string.Join(' ', McpOAuth.GrantableScopes)
        });
    }

    private ClaimsIdentity BuildIdentity(User user, IEnumerable<string> scopes)
    {
        var identity = new ClaimsIdentity(
            authenticationType: TokenValidationParameters.DefaultAuthenticationType,
            nameType: Claims.Name, roleType: Claims.Role);

        identity.SetClaim(Claims.Subject, user.Id.ToString())
            // The MCP tools and the per-user rate limiter read the user id from NameIdentifier.
            .SetClaim(ClaimTypes.NameIdentifier, user.Id.ToString())
            .SetClaim(CredentialVersion.ClaimType, CredentialVersion.Of(user.SecurityStamp));

        identity.SetScopes(scopes);
        identity.SetResources(_urls.ResourceString);
        // /mcp compares the credential version with the user's current one on every request.
        identity.SetDestinations(claim => claim.Type switch
        {
            Claims.Subject or ClaimTypes.NameIdentifier or CredentialVersion.ClaimType => [Destinations.AccessToken],
            _ => []
        });
        return identity;
    }

    private static bool IsEligible(User? user) => McpOAuth.IsEligible(user);

    private static string SanitizeName(string? name)
    {
        var cleaned = new string((name ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0)
            cleaned = "Unnamed app";
        return cleaned.Length > 80 ? cleaned[..80] : cleaned;
    }

    /// <summary>Errors returned to the client through OpenIddict (to the redirect URI once it is validated).</summary>
    private IActionResult Deny(string error, string description) => Forbid(
        new AuthenticationProperties(new Dictionary<string, string?>
        {
            [OpenIddictServerAspNetCoreConstants.Properties.Error] = error,
            [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description
        }),
        OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);

    private ObjectResult RegistrationError(string error, string description) =>
        BadRequest(new Dictionary<string, string> { ["error"] = error, ["error_description"] = description });

    public sealed class ClientRegistrationRequest
    {
        [JsonPropertyName("redirect_uris")] public List<string>? RedirectUris { get; set; }
        [JsonPropertyName("client_name")] public string? ClientName { get; set; }
        [JsonPropertyName("token_endpoint_auth_method")] public string? TokenEndpointAuthMethod { get; set; }
        [JsonPropertyName("grant_types")] public List<string>? GrantTypes { get; set; }
        [JsonPropertyName("response_types")] public List<string>? ResponseTypes { get; set; }
    }

    public sealed class ClientRegistrationResponse
    {
        [JsonPropertyName("client_id")] public required string ClientId { get; init; }
        [JsonPropertyName("client_id_issued_at")] public long ClientIdIssuedAt { get; init; }
        [JsonPropertyName("client_name")] public required string ClientName { get; init; }
        [JsonPropertyName("redirect_uris")] public required List<string> RedirectUris { get; init; }
        [JsonPropertyName("grant_types")] public required string[] GrantTypes { get; init; }
        [JsonPropertyName("response_types")] public required string[] ResponseTypes { get; init; }
        [JsonPropertyName("token_endpoint_auth_method")] public required string TokenEndpointAuthMethod { get; init; }
        [JsonPropertyName("scope")] public required string Scope { get; init; }
    }
}
