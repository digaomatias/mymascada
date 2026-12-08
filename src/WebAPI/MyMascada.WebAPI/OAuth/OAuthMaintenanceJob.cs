using Microsoft.EntityFrameworkCore;
using MyMascada.Infrastructure.Data;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace MyMascada.WebAPI.OAuth;

public interface IOAuthMaintenanceJob
{
    Task RunAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Daily cleanup for the connector OAuth server: removes expired or revoked tokens and grants,
/// stale consent requests, and self-registered clients that never completed a sign-in.
/// </summary>
public sealed class OAuthMaintenanceJob : IOAuthMaintenanceJob
{
    private static readonly TimeSpan UnusedClientLifetime = TimeSpan.FromDays(1);

    private readonly ApplicationDbContext _db;
    private readonly IOpenIddictTokenManager _tokens;
    private readonly IOpenIddictAuthorizationManager _authorizations;
    private readonly ILogger<OAuthMaintenanceJob> _logger;

    public OAuthMaintenanceJob(ApplicationDbContext db, IOpenIddictTokenManager tokens,
        IOpenIddictAuthorizationManager authorizations, ILogger<OAuthMaintenanceJob> logger)
    {
        _db = db;
        _tokens = tokens;
        _authorizations = authorizations;
        _logger = logger;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        // Keep used refresh tokens until they have expired: local apps may present one again until
        // then (NativeAppRefreshTokenReuse), and a pruned token would sign them out early.
        var threshold = DateTimeOffset.UtcNow - McpOAuth.RefreshTokenLifetime - TimeSpan.FromDays(1);
        var abandoned = await RevokeAbandonedGrantsAsync(cancellationToken);
        var tokens = await _tokens.PruneAsync(threshold, cancellationToken);
        var grants = await _authorizations.PruneAsync(threshold, cancellationToken);

        var now = DateTime.UtcNow;
        var interactions = await _db.OAuthConsentInteractions
            .Where(i => i.ExpiresAt < now.AddHours(-1))
            .ExecuteDeleteAsync(cancellationToken);

        var clients = await DeleteUnusedClientsAsync(cancellationToken);

        _logger.LogInformation(
            "OAuth maintenance revoked {Abandoned} abandoned grants and pruned {Tokens} tokens, {Grants} grants, {Interactions} consent requests and {Clients} unused clients",
            abandoned, tokens, grants, interactions, clients);
    }

    /// <summary>
    /// Grants the user approved but whose app never exchanged the code (the sign-in did not finish).
    /// Revoked after a day; pruning removes them later.
    /// </summary>
    private Task<int> RevokeAbandonedGrantsAsync(CancellationToken cancellationToken)
    {
        var cutoff = DateTime.UtcNow - UnusedClientLifetime;
        return _db.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>()
            .Where(a => a.Status == Statuses.Valid && a.CreationDate < cutoff &&
                        !a.Tokens.Any(t => t.Type == TokenTypeIdentifiers.AccessToken ||
                                           t.Type == TokenTypeIdentifiers.RefreshToken))
            .ExecuteUpdateAsync(setters => setters.SetProperty(a => a.Status, Statuses.Revoked), cancellationToken);
    }

    private Task<int> DeleteUnusedClientsAsync(CancellationToken cancellationToken) =>
        ConnectorRegistrations.DeleteUnusedOlderThanAsync(_db, DateTimeOffset.UtcNow - UnusedClientLifetime, cancellationToken);
}
