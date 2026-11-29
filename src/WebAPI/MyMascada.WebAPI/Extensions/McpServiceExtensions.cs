using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;
using MyMascada.WebAPI.Mcp;

namespace MyMascada.WebAPI.Extensions;

public static class McpServiceExtensions
{
    private const string Path = "/mcp";
    private const string Policy = "MyMascadaMcp";
    private const long MaxBodyBytes = 64 * 1024;

    /// <summary>
    /// The endpoint is opt-in outside Development so that deploying the code does not expose it.
    /// </summary>
    public static bool IsEnabled(IConfiguration configuration, IHostEnvironment environment) =>
        configuration.GetValue<bool?>("Mcp:Enabled") ?? environment.IsDevelopment();

    public static IServiceCollection AddMyMascadaMcp(this IServiceCollection services)
    {
        services.AddScoped<McpToolContext>();
        services.AddAuthorizationBuilder().AddPolicy(Policy, policy => policy
            .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireAssertion(context =>
                Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) &&
                userId != Guid.Empty &&
                long.TryParse(context.User.FindFirstValue(JwtRegisteredClaimNames.Exp), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var expiry) &&
                expiry > DateTimeOffset.UtcNow.ToUnixTimeSeconds()));

        services.AddMcpServer(options =>
        {
            options.ServerInfo = new() { Name = "mymascada", Version = "1.0.0" };
        })
        .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
        .WithRequestFilters(filters => filters.AddCallToolFilter(next =>
            (request, cancellationToken) => McpToolRequests.InvokeAsync(next, request, cancellationToken)))
        .WithTools<AccountTools>()
        .WithTools<TransactionTools>()
        .WithTools<CategoryTools>()
        .WithTools<RuleTools>()
        .WithTools<BankTools>()
        .WithTools<InsightTools>();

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
