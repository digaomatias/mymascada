using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Server;
using MyMascada.WebAPI.Mcp;
using MyMascada.WebAPI.OAuth;

namespace MyMascada.WebAPI.Extensions;

public static class McpServiceExtensions
{
    private const string Path = "/mcp";
    private const string Policy = "MyMascadaMcp";
    private const long MaxBodyBytes = 64 * 1024;

    /// <summary>
    /// Tool results keep their null properties. Each output schema lists every record property as
    /// required (nullable ones typed as "T or null"), and clients that validate results against it,
    /// such as OpenBot, reject a reply that leaves one out. The SDK's default options omit nulls.
    /// </summary>
    internal static readonly JsonSerializerOptions ToolJson = new(McpJsonUtilities.DefaultOptions)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    /// <summary>
    /// The endpoint is opt-in outside Development so that deploying the code does not expose it.
    /// </summary>
    public static bool IsEnabled(IConfiguration configuration, IHostEnvironment environment) =>
        configuration.GetValue<bool?>("Mcp:Enabled") ?? environment.IsDevelopment();

    /// <summary>
    /// Web sign-in tokens on /mcp are a local convenience (tests, hand-run clients). They default to
    /// Development only; production clients such as Claude use connector OAuth tokens.
    /// </summary>
    public static bool AllowsWebTokens(IConfiguration configuration, IHostEnvironment environment) =>
        configuration.GetValue<bool?>("Mcp:AllowWebTokens") ?? environment.IsDevelopment();

    /// <param name="urls">The OAuth server's public URLs; null when connector OAuth is not registered.</param>
    public static IServiceCollection AddMyMascadaMcp(this IServiceCollection services, McpOAuthUrls? urls,
        bool allowWebTokens)
    {
        if (urls is null && !allowWebTokens)
            throw new InvalidOperationException("MCP needs connector OAuth or web tokens to authenticate callers.");

        services.AddScoped<McpToolContext>();

        var authentication = services.AddAuthentication()
            .AddScheme<McpTokenAuthenticationOptions, McpTokenAuthenticationHandler>(McpOAuth.TokenScheme, options =>
            {
                options.AllowWebTokens = allowWebTokens;
                options.AllowConnectorTokens = urls is not null;
            });

        // Serves the protected-resource metadata and, on 401, points clients at it
        // (WWW-Authenticate: Bearer resource_metadata=...). Authentication itself is the token scheme's.
        authentication.AddMcp(options =>
        {
            options.ForwardAuthenticate = McpOAuth.TokenScheme;
            if (urls is not null)
            {
                options.ResourceMetadata = new ProtectedResourceMetadata
                {
                    Resource = urls.ResourceString,
                    AuthorizationServers = [urls.IssuerString],
                    ScopesSupported = [.. McpOAuth.GrantableScopes],
                    BearerMethodsSupported = ["header"],
                    ResourceName = "MyMascada"
                };
            }
        });

        services.AddAuthorizationBuilder().AddPolicy(Policy, policy => policy
            .AddAuthenticationSchemes(McpAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireAssertion(context =>
                Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) &&
                userId != Guid.Empty &&
                McpOAuth.MayConnect(context.User) &&
                // Web JWTs: refuse within the validator's clock-skew window too.
                (context.User.FindFirstValue(JwtRegisteredClaimNames.Exp) is not { } exp ||
                 (long.TryParse(exp, NumberStyles.None, CultureInfo.InvariantCulture, out var expiry) &&
                  expiry > DateTimeOffset.UtcNow.ToUnixTimeSeconds()))));

        services.AddMcpServer(options =>
        {
            options.ServerInfo = new() { Name = "mymascada", Version = "1.0.0" };
        })
        .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
        .WithRequestFilters(filters => filters
            .AddCallToolFilter(next =>
                (request, cancellationToken) => McpToolRequests.InvokeAsync(next, request, cancellationToken))
            .AddListToolsFilter(next =>
                (request, cancellationToken) => McpToolRequests.ListAsync(next, request, cancellationToken)))
        .WithTools<AccountTools>(ToolJson)
        .WithTools<TransactionTools>(ToolJson)
        .WithTools<CategoryTools>(ToolJson)
        .WithTools<RuleTools>(ToolJson)
        .WithTools<BankTools>(ToolJson)
        .WithTools<InsightTools>(ToolJson)
        .WithTools<ImportTools>(ToolJson);

        return services;
    }

    public static IApplicationBuilder UseMyMascadaMcpRequestControls(this IApplicationBuilder app)
    {
        return app.UseWhen(context => context.Request.Path.StartsWithSegments(Path), branch =>
        {
            branch.Use(async (context, next) =>
            {
                context.Response.OnStarting(() =>
                {
                    context.Response.Headers.CacheControl = "no-store";
                    return Task.CompletedTask;
                });

                if (context.Request.Headers.TryGetValue("Origin", out var origin) &&
                    (origin.Count != 1 ||
                     !string.Equals(origin[0], $"{context.Request.Scheme}://{context.Request.Host}",
                         StringComparison.OrdinalIgnoreCase)))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                if (context.Request.ContentLength > MaxBodyBytes)
                {
                    context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                    return;
                }

                var requestBody = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (requestBody is { IsReadOnly: false } &&
                    (requestBody.MaxRequestBodySize is null || requestBody.MaxRequestBodySize > MaxBodyBytes))
                {
                    requestBody.MaxRequestBodySize = MaxBodyBytes;
                }

                await next(context);
            });
        });
    }

    public static IEndpointConventionBuilder MapMyMascadaMcp(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapMcp(Path)
            .RequireAuthorization(Policy)
            .RequireRateLimiting(RateLimitingServiceExtensions.Policies.Standard);
}
