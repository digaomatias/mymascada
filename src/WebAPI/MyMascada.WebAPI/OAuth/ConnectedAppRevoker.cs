using MyMascada.Application.Common.Interfaces;
using OpenIddict.Abstractions;

namespace MyMascada.WebAPI.OAuth;

public sealed class ConnectedAppRevoker : IConnectedAppRevoker
{
    private readonly IOpenIddictAuthorizationManager _authorizations;
    private readonly IOpenIddictTokenManager _tokens;
    private readonly ILogger<ConnectedAppRevoker> _logger;

    public ConnectedAppRevoker(IOpenIddictAuthorizationManager authorizations, IOpenIddictTokenManager tokens,
        ILogger<ConnectedAppRevoker> logger)
    {
        _authorizations = authorizations;
        _tokens = tokens;
        _logger = logger;
    }

    public async Task RevokeAllAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var subject = userId.ToString();
        var grants = await _authorizations.RevokeBySubjectAsync(subject, cancellationToken);
        var tokens = await _tokens.RevokeBySubjectAsync(subject, cancellationToken);
        if (grants > 0 || tokens > 0)
            _logger.LogInformation("Revoked {Grants} connected-app grants and {Tokens} tokens for {UserId}",
                grants, tokens, userId);
    }
}
