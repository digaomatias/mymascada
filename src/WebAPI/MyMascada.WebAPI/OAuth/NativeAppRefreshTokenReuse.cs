using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;
using static OpenIddict.Server.OpenIddictServerHandlerFilters;
using static OpenIddict.Server.OpenIddictServerHandlers.Protection;

namespace MyMascada.WebAPI.OAuth;

/// <summary>
/// Takes the place of OpenIddict's <see cref="ValidateTokenEntry"/> so that an app on the user's
/// computer (a native client, registered with loopback redirects) may present a refresh token it has
/// already used, until that token expires, instead of having the whole grant revoked as a replay.
///
/// OpenBot (desktop) swaps its first refresh token straight after sign-in, keeps the old one, and
/// sends it again when its access token runs out; the strict check signed it out every time. Web
/// clients such as claude.ai keep OpenIddict's check unchanged (reuse allowed only within the short
/// leeway). A reused token still fails once the grant is disconnected or the password changes.
/// </summary>
public sealed class NativeAppRefreshTokenReuse : IOpenIddictServerHandler<ValidateTokenContext>
{
    private readonly IOpenIddictTokenManager _tokens;
    private readonly IOpenIddictApplicationManager _applications;
    private readonly ValidateTokenEntry _builtIn;
    private readonly ILogger<NativeAppRefreshTokenReuse> _logger;

    public NativeAppRefreshTokenReuse(IOpenIddictAuthorizationManager authorizations, IOpenIddictTokenManager tokens,
        IOpenIddictApplicationManager applications, ILogger<NativeAppRefreshTokenReuse> logger)
    {
        _tokens = tokens;
        _applications = applications;
        _builtIn = new ValidateTokenEntry(authorizations, tokens);
        _logger = logger;
    }

    /// <summary>Same filters and position as the built-in handler it replaces.</summary>
    public static OpenIddictServerHandlerDescriptor Descriptor { get; }
        = OpenIddictServerHandlerDescriptor.CreateBuilder<ValidateTokenContext>()
            .AddFilter<RequireDegradedModeDisabled>()
            .AddFilter<RequireTokenStorageEnabled>()
            .AddFilter<RequireTokenIdResolved>()
            .UseScopedHandler<NativeAppRefreshTokenReuse>()
            .SetOrder(ValidateTokenEntry.Descriptor.Order)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    public async ValueTask HandleAsync(ValidateTokenContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (await IsUsedRefreshTokenOfNativeAppAsync(context))
        {
            // The built-in handler accepts a redeemed refresh token inside its leeway the same way:
            // by returning without rejecting. Expiry and the grant's status are checked by other handlers.
            _logger.LogInformation("Accepted a reused refresh token {TokenId} from a local app", context.TokenId);
            return;
        }

        await _builtIn.HandleAsync(context);
    }

    private async ValueTask<bool> IsUsedRefreshTokenOfNativeAppAsync(ValidateTokenContext context)
    {
        if (context.Principal is null || string.IsNullOrEmpty(context.TokenId) ||
            !context.Principal.HasTokenType(TokenTypeIdentifiers.RefreshToken))
            return false;

        var token = await _tokens.FindByIdAsync(context.TokenId, context.CancellationToken);
        if (token is null || !await _tokens.HasStatusAsync(token, Statuses.Redeemed, context.CancellationToken))
            return false;

        var applicationId = await _tokens.GetApplicationIdAsync(token, context.CancellationToken);
        var application = string.IsNullOrEmpty(applicationId)
            ? null
            : await _applications.FindByIdAsync(applicationId, context.CancellationToken);
        return application is not null &&
               await _applications.HasApplicationTypeAsync(application, ApplicationTypes.Native, context.CancellationToken);
    }
}
