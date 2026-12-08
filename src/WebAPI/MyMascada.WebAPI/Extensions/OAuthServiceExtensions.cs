using Microsoft.AspNetCore.DataProtection;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Infrastructure.Data;
using MyMascada.WebAPI.OAuth;
using OpenIddict.Abstractions;
using OpenIddict.Server;

namespace MyMascada.WebAPI.Extensions;

/// <summary>
/// OAuth 2.1 authorization server (OpenIddict) that lets MCP clients such as Claude connect to /mcp
/// on the user's behalf. The grant store is always registered so credential changes and account
/// deletion can revoke grants; the protocol endpoints are only published while MCP is enabled.
/// </summary>
public static class OAuthServiceExtensions
{
    /// <param name="bulkOperations">False only for EF providers without ExecuteUpdate/ExecuteDelete (tests).</param>
    public static IServiceCollection AddConnectedAppGrantStore(this IServiceCollection services, bool bulkOperations = true)
    {
        services.AddOpenIddict()
            .AddCore(options =>
            {
                var store = options.UseEntityFrameworkCore()
                    .UseDbContext<ApplicationDbContext>()
                    .ReplaceDefaultEntities<Guid>();
                if (!bulkOperations)
                    store.DisableBulkOperations();
            });

        services.AddScoped<IConnectedAppRevoker, ConnectedAppRevoker>();
        return services;
    }

    public static IServiceCollection AddMyMascadaOAuthServer(
        this IServiceCollection services, McpOAuthUrls urls, string keysDirectory, bool allowInsecureHttp)
    {
        services.AddSingleton(urls);
        services.AddScoped<ConsentInteractionStore>();
        services.AddScoped<IOAuthMaintenanceJob, OAuthMaintenanceJob>();

        // The keys are read once at startup and protected with the API's persisted Data Protection
        // key ring (same directory and application name as Program.cs).
        var dataProtection = DataProtectionProvider.Create(new DirectoryInfo(keysDirectory),
            builder => builder.SetApplicationName("MyMascada"));
        var (signingKey, encryptionKey) = OAuthKeyStore.LoadOrCreate(keysDirectory, dataProtection);

        services.AddOpenIddict()
            .AddServer(options =>
            {
                options.SetIssuer(urls.Issuer);
                options.SetAuthorizationEndpointUris(McpOAuth.AuthorizePath)
                    .SetTokenEndpointUris(McpOAuth.TokenPath)
                    .SetRevocationEndpointUris(McpOAuth.RevokePath)
                    .SetJsonWebKeySetEndpointUris(".well-known/jwks")
                    // RFC 8414 discovery (what MCP clients ask for first) plus the OIDC alias.
                    .SetConfigurationEndpointUris(
                        ".well-known/oauth-authorization-server",
                        ".well-known/openid-configuration");

                options.AllowAuthorizationCodeFlow()
                    .AllowRefreshTokenFlow()
                    .RequireProofKeyForCodeExchange();

                options.RegisterScopes(McpOAuth.GrantableScopes);
                options.RegisterResources(urls.ResourceString);

                options.SetAuthorizationCodeLifetime(TimeSpan.FromMinutes(2))
                    .SetAccessTokenLifetime(TimeSpan.FromMinutes(15))
                    .SetRefreshTokenLifetime(McpOAuth.RefreshTokenLifetime)
                    // Rolling refresh tokens (the default): each refresh returns a new refresh token.
                    // A redeemed token stays usable for 30 seconds so a client whose response was lost
                    // can retry; after that, reuse revokes the whole grant. Apps on the user's computer
                    // may reuse one until it expires (NativeAppRefreshTokenReuse).
                    .SetRefreshTokenReuseLeeway(TimeSpan.FromSeconds(30));
                options.RemoveEventHandler(OpenIddictServerHandlers.Protection.ValidateTokenEntry.Descriptor);
                options.AddEventHandler(NativeAppRefreshTokenReuse.Descriptor);

                options.AddSigningKey(signingKey).AddEncryptionKey(encryptionKey);

                // Only S256 PKCE (OpenIddict also accepts "plain" by default).
                options.Configure(server =>
                {
                    server.CodeChallengeMethods.Clear();
                    server.CodeChallengeMethods.Add(OpenIddictConstants.CodeChallengeMethods.Sha256);
                });

                // Runs after OpenIddict's own discovery handlers: advertise dynamic registration, and
                // "none" as the only client authentication method, since every registered client is a
                // public client using PKCE (Claude picks how to register from this list).
                options.AddEventHandler<OpenIddictServerEvents.HandleConfigurationRequestContext>(handler =>
                    handler.UseInlineHandler(context =>
                    {
                        context.Metadata["registration_endpoint"] =
                            new Uri(urls.Issuer, McpOAuth.RegisterPath).AbsoluteUri;
                        context.TokenEndpointAuthenticationMethods.Clear();
                        context.TokenEndpointAuthenticationMethods.Add(OpenIddictConstants.ClientAuthenticationMethods.None);
                        context.RevocationEndpointAuthenticationMethods.Clear();
                        context.RevocationEndpointAuthenticationMethods.Add(OpenIddictConstants.ClientAuthenticationMethods.None);
                        return default;
                    }).SetOrder(int.MaxValue - 1000));

                var aspNetCore = options.UseAspNetCore()
                    .EnableAuthorizationEndpointPassthrough()
                    .EnableTokenEndpointPassthrough();
                if (allowInsecureHttp)
                    aspNetCore.DisableTransportSecurityRequirement();
            })
            .AddValidation(options =>
            {
                options.UseLocalServer();
                options.UseAspNetCore();
                options.AddAudiences(urls.ResourceString);
                // Check the database on every request so disconnecting an app, or a password change,
                // stops its access tokens immediately rather than when they expire.
                options.EnableTokenEntryValidation();
                options.EnableAuthorizationEntryValidation();
            });

        return services;
    }
}
