using System.Security.Claims;
using Asp.Versioning;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Common.Security;
using MyMascada.WebAPI.OAuth;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace MyMascada.WebAPI.Controllers;

/// <summary>
/// Web-app endpoints behind the "connect an app" consent page and the Connected apps settings.
/// These accept only the web sign-in token, never a connector token.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/connected-apps")]
[Route("api/latest/connected-apps")]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class ConnectedAppsController : ControllerBase
{
    private readonly ConsentInteractionStore _interactions;
    private readonly IOpenIddictApplicationManager _applications;
    private readonly IOpenIddictAuthorizationManager _authorizations;
    private readonly IOpenIddictTokenManager _tokens;
    private readonly IUserRepository _users;
    private readonly ICurrentUserService _currentUser;
    private readonly McpOAuthUrls _urls;
    private readonly ILogger<ConnectedAppsController> _logger;

    public ConnectedAppsController(ConsentInteractionStore interactions, IOpenIddictApplicationManager applications,
        IOpenIddictAuthorizationManager authorizations, IOpenIddictTokenManager tokens, IUserRepository users,
        ICurrentUserService currentUser, McpOAuthUrls urls, ILogger<ConnectedAppsController> logger)
    {
        _interactions = interactions;
        _applications = applications;
        _authorizations = authorizations;
        _tokens = tokens;
        _users = users;
        _currentUser = currentUser;
        _urls = urls;
        _logger = logger;
    }

    /// <summary>Describes a pending consent request so the page can show what is being asked.</summary>
    [HttpPost("consent/describe")]
    public async Task<ActionResult<ConsentRequestDto>> Describe([FromBody] ConsentHandleRequest body, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        var interaction = await _interactions.FindLiveAsync(body.Interaction, ct);
        if (interaction is null || interaction.DecidedAt is not null)
            return NotFound();
        // Only the browser that started the request may see or answer it, so a forwarded consent
        // link cannot be approved by someone else for the sender's app.
        if (!ConsentInteractionStore.IsFromStartingBrowser(interaction, body.Interaction, Request.Cookies))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "otherBrowser" });

        var application = await _applications.FindByClientIdAsync(interaction.ClientId, ct);
        if (application is null)
            return NotFound();

        var user = await _users.GetByIdAsync(_currentUser.GetUserId());
        var requested = interaction.RequestedScopes.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        return new ConsentRequestDto(
            ClientName: await _applications.GetDisplayNameAsync(application, ct) ?? interaction.ClientId,
            Destination: DescribeDestination([RequestedRedirect(interaction) ?? string.Empty]),
            RedirectHost: RedirectHost(interaction),
            AccountId: _currentUser.GetUserId(),
            AccountEmail: user?.Email ?? string.Empty,
            // A client that names no MCP scope gets the read-only default; write must be asked for.
            WriteRequested: requested.Contains(McpOAuth.WriteScope) ||
                            !requested.Any(s => s is McpOAuth.ReadScope or McpOAuth.WriteScope),
            ExpiresAt: interaction.ExpiresAt);
    }

    /// <summary>Records the user's answer and returns where the browser goes next.</summary>
    [HttpPost("consent/decide")]
    public async Task<ActionResult<ConsentDecisionResultDto>> Decide([FromBody] ConsentDecisionRequest body, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        var userId = _currentUser.GetUserId();
        var user = await _users.GetByIdAsync(userId);
        if (user is null)
            return Unauthorized();

        // A web sign-in from before a password change cannot grant new access.
        if (User.FindFirstValue(CredentialVersion.ClaimType) != CredentialVersion.Of(user.SecurityStamp))
            return Unauthorized(new { error = "reauthenticate" });

        // The decision is for the account the page showed; a sign-in as someone else in another tab
        // since then must not silently grant that other account.
        if (body.AccountId != userId)
            return Conflict(new { error = "accountChanged" });

        var interaction = await _interactions.FindLiveAsync(body.Interaction, ct);
        if (interaction is null)
            return NotFound();
        if (!ConsentInteractionStore.IsFromStartingBrowser(interaction, body.Interaction, Request.Cookies))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "otherBrowser" });

        var requested = interaction.RequestedScopes.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var writeRequested = requested.Contains(McpOAuth.WriteScope) ||
                             !requested.Any(s => s is McpOAuth.ReadScope or McpOAuth.WriteScope);
        var granted = new List<string> { McpOAuth.ReadScope };
        if (body.AllowChanges && writeRequested)
            granted.Add(McpOAuth.WriteScope);

        if (!await _interactions.DecideAsync(interaction, userId, body.Approve, granted,
                CredentialVersion.Of(user.SecurityStamp), ct))
            return Conflict();

        _logger.LogInformation("User {UserId} {Decision} connector client {ClientId}",
            userId, body.Approve ? "approved" : "declined", interaction.ClientId);

        var continueUrl = new Uri(_urls.Issuer,
            $"{McpOAuth.AuthorizePath}{interaction.RequestQuery}&mm_interaction={Uri.EscapeDataString(body.Interaction)}");
        return new ConsentDecisionResultDto(continueUrl.AbsoluteUri);
    }

    /// <summary>Apps the signed-in user has connected and not disconnected.</summary>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<ConnectedAppDto>>> List(CancellationToken ct)
    {
        var subject = _currentUser.GetUserId().ToString();
        var apps = new List<ConnectedAppDto>();
        await foreach (var authorization in _authorizations.FindBySubjectAsync(subject, ct))
        {
            if (!await _authorizations.HasStatusAsync(authorization, Statuses.Valid, ct) ||
                !await _authorizations.HasTypeAsync(authorization, AuthorizationTypes.Permanent, ct))
                continue;

            var id = (await _authorizations.GetIdAsync(authorization, ct))!;
            // Approved but never completed (the app did not exchange its code): not connected.
            if (!await HasIssuedTokensAsync(id, ct))
                continue;

            var applicationId = await _authorizations.GetApplicationIdAsync(authorization, ct);
            var application = applicationId is null ? null : await _applications.FindByIdAsync(applicationId, ct);
            var scopes = await _authorizations.GetScopesAsync(authorization, ct);
            apps.Add(new ConnectedAppDto(
                Id: id,
                Name: application is null ? "Unknown app" : await _applications.GetDisplayNameAsync(application, ct) ?? "Unknown app",
                Destination: application is null ? "unknown" : DescribeDestination(await _applications.GetRedirectUrisAsync(application, ct)),
                ConnectedAt: (await _authorizations.GetCreationDateAsync(authorization, ct))?.UtcDateTime,
                CanMakeChanges: scopes.Contains(McpOAuth.WriteScope)));
        }

        return apps.OrderByDescending(app => app.ConnectedAt).ToList();
    }

    /// <summary>Disconnects an app: its grant and every token issued under it stop working at once.</summary>
    [HttpDelete("{id}")]
    public async Task<IActionResult> Disconnect(string id, CancellationToken ct)
    {
        var authorization = await _authorizations.FindByIdAsync(id, ct);
        var subject = _currentUser.GetUserId().ToString();
        if (authorization is null || await _authorizations.GetSubjectAsync(authorization, ct) != subject)
            return NotFound();

        if (!await _authorizations.TryRevokeAsync(authorization, ct) &&
            !await _authorizations.HasStatusAsync(authorization, Statuses.Revoked, ct))
            return Conflict();
        await _tokens.RevokeByAuthorizationIdAsync(id, ct);
        _logger.LogInformation("User {UserId} disconnected connector grant {AuthorizationId}", subject, id);
        return NoContent();
    }

    private async Task<bool> HasIssuedTokensAsync(string authorizationId, CancellationToken ct)
    {
        await foreach (var token in _tokens.FindByAuthorizationIdAsync(authorizationId, ct))
        {
            var type = await _tokens.GetTypeAsync(token, ct);
            var expires = await _tokens.GetExpirationDateAsync(token, ct);
            if ((type is TokenTypeIdentifiers.AccessToken or TokenTypeIdentifiers.RefreshToken) &&
                await _tokens.HasStatusAsync(token, Statuses.Valid, ct) &&
                (expires is null || expires > DateTimeOffset.UtcNow))
                return true;
        }
        return false;
    }

    /// <summary>The redirect_uri of this request (already validated by OpenIddict against the client).</summary>
    private static string? RequestedRedirect(Domain.Entities.OAuthConsentInteraction interaction) =>
        Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(interaction.RequestQuery)
            .TryGetValue("redirect_uri", out var value) ? value.ToString() : null;

    /// <summary>The exact host (and port, for loopback) the code will be sent to.</summary>
    private static string RedirectHost(Domain.Entities.OAuthConsentInteraction interaction) =>
        Uri.TryCreate(RequestedRedirect(interaction), UriKind.Absolute, out var uri)
            ? uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}"
            : string.Empty;

    /// <summary>Where the app sends the user back to: Claude's website, or a program on their computer.</summary>
    private static string DescribeDestination(IEnumerable<string> redirects) =>
        redirects.Any(uri => uri == ConnectorRedirectUris.ClaudeCallback) ? "claude.ai"
        : redirects.Any(uri => ConnectorRedirectUris.TryParseLoopback(uri, out _) ||
                               uri.StartsWith("http://localhost/", StringComparison.Ordinal) ||
                               uri.StartsWith("http://127.0.0.1/", StringComparison.Ordinal)) ? "localhost"
        : "unknown";

    public sealed record ConsentHandleRequest(string Interaction);
    public sealed record ConsentDecisionRequest(string Interaction, bool Approve, bool AllowChanges, Guid AccountId);
    public sealed record ConsentRequestDto(string ClientName, string Destination, string RedirectHost,
        Guid AccountId, string AccountEmail, bool WriteRequested, DateTime ExpiresAt);
    public sealed record ConsentDecisionResultDto(string ContinueUrl);
    public sealed record ConnectedAppDto(string Id, string Name, string Destination, DateTime? ConnectedAt,
        bool CanMakeChanges);
}
