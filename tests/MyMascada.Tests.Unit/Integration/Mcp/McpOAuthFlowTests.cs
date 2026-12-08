using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Asp.Versioning;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Common.Security;
using MyMascada.Application.Features.Transactions.Queries;
using MyMascada.Domain.Entities;
using MyMascada.Domain.Enums;
using MyMascada.Infrastructure.Data;
using MyMascada.Infrastructure.Repositories;
using MyMascada.Infrastructure.Services;
using MyMascada.Infrastructure.Services.Logging;
using MyMascada.WebAPI.Controllers;
using MyMascada.WebAPI.Extensions;
using MyMascada.WebAPI.OAuth;
using MyMascada.WebAPI.Services;
using NSubstitute;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using Xunit;

namespace MyMascada.Tests.Unit.Integration.Mcp;

/// <summary>
/// The connector OAuth flow end to end over HTTP: dynamic registration, consent through the web API,
/// the browser-bound continuation, code exchange, MCP calls with the connector token, refresh,
/// and every way a grant ends.
/// </summary>
public sealed class McpOAuthFlowTests : IAsyncLifetime
{
    private const string Issuer = "mymascada-oauth-test";
    private const string Audience = "mymascada-oauth-test-api";
    private const string Api = "http://localhost";
    private const string Frontend = "http://frontend.test";
    private const string Resource = Api + "/mcp";
    private const string ClaudeCallback = "https://claude.ai/api/mcp/auth_callback";

    private readonly string _key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly string _keysDirectory = Path.Combine(Path.GetTempPath(), "mm-oauth-test-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _userId = Guid.NewGuid();
    private WebApplication _host = null!;
    private TestServer _server = null!;

    public async Task InitializeAsync()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Key"] = _key, ["Jwt:Issuer"] = Issuer, ["Jwt:Audience"] = Audience,
            ["App:ApiBaseUrl"] = Api, ["App:FrontendUrl"] = Frontend,
            // Every test request shares one client IP; the per-IP sign-in limit is covered separately.
            ["RateLimiting:Authentication:PermitLimit"] = "1000"
        }).Build();
        var database = Guid.NewGuid().ToString("N");

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        var services = builder.Services;
        services.AddControllers().AddApplicationPart(typeof(OAuthController).Assembly);
        services.AddApiVersioning(options =>
        {
            options.DefaultApiVersion = new ApiVersion(1, 0);
            options.AssumeDefaultVersionWhenUnspecified = true;
            options.ApiVersionReader = new UrlSegmentApiVersionReader();
        }).AddMvc();
        services.AddHttpContextAccessor();
        services.AddLocalization(options => options.ResourcesPath = "Resources");
        services.AddLocalizationServices();
        services.AddJwtAuthentication(config);
        services.AddRateLimitingConfiguration(config);
        services.AddDbContext<ApplicationDbContext>(options => options.UseInMemoryDatabase(database)
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)));

        var urls = McpOAuthUrls.From(config, builder.Environment);
        // EF InMemory has no ExecuteUpdate/ExecuteDelete; production uses PostgreSQL bulk operations.
        services.AddConnectedAppGrantStore(bulkOperations: false);
        services.AddMyMascadaOAuthServer(urls, _keysDirectory, allowInsecureHttp: true);
        services.AddMyMascadaMcp(urls, allowWebTokens: false);

        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped<ICurrentUserService, CurrentUserService>();
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IAccountAccessService, AccountAccessService>();
        services.AddScoped<IAccountRepository, AccountRepository>();
        services.AddScoped<ITransactionQueryService, TransactionQueryService>();
        services.AddScoped<ITransactionRepository, TransactionRepository>();
        services.AddScoped<ICategoryRepository, CategoryRepository>();
        services.AddScoped<ICategorizationRuleRepository, CategorizationRuleRepository>();
        services.AddScoped<IBankConnectionRepository, BankConnectionRepository>();
        services.AddScoped(typeof(IApplicationLogger<>), typeof(ApplicationLoggerAdapter<>));
        services.AddSingleton(Substitute.For<IBankSyncJobService>());
        services.AddSingleton(Substitute.For<IBankProviderFactory>());
        services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(GetTransactionsQuery).Assembly));

        _host = builder.Build();
        _host.UseRequestLocalization();
        _host.UseRouting();
        _host.UseMyMascadaMcpRequestControls();
        _host.UseAuthentication();
        _host.UseAuthorization();
        _host.UseRateLimiter();
        _host.MapControllers();
        _host.MapMyMascadaMcp();
        await _host.StartAsync();
        _server = _host.GetTestServer();

        await using var scope = _server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.Users.Add(new User { Id = _userId, Email = "owner@example.test", UserName = "owner", EmailConfirmed = true });
        db.Accounts.Add(new Account { UserId = _userId, Name = "OAuth fixture checking", Currency = "NZD", Type = AccountType.Checking });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        await _host.DisposeAsync();
        if (Directory.Exists(_keysDirectory))
            Directory.Delete(_keysDirectory, recursive: true);
    }

    [Fact]
    public async Task DiscoveryPointsClaudeAtThisAuthorizationServer()
    {
        using var http = _server.CreateClient();

        using var unauthorized = await http.PostAsync("/mcp", JsonContent.Create(new { }));
        unauthorized.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        unauthorized.Headers.WwwAuthenticate.ToString().Should()
            .Contain("resource_metadata=\"http://localhost/.well-known/oauth-protected-resource/mcp\"");

        var resource = await http.GetFromJsonAsync<JsonElement>("/.well-known/oauth-protected-resource/mcp");
        resource.GetProperty("resource").GetString().Should().Be(Resource);
        var issuer = resource.GetProperty("authorization_servers")[0].GetString();

        var server = await http.GetFromJsonAsync<JsonElement>("/.well-known/oauth-authorization-server");
        server.GetProperty("issuer").GetString().Should().Be(issuer);
        server.GetProperty("registration_endpoint").GetString().Should().Be(Api + "/oauth/register");
        server.GetProperty("code_challenge_methods_supported").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("S256");
        server.GetProperty("scopes_supported").EnumerateArray().Select(e => e.GetString())
            .Should().Contain(["mcp:read", "mcp:write", "offline_access"]);
    }

    [Fact]
    public async Task ReadOnlyGrantCanReadButNotChangeAnything()
    {
        var client = await RegisterAsync(ClaudeCallback);
        var tokens = await ConnectAsync(client, ClaudeCallback, allowChanges: false);
        tokens.GetProperty("scope").GetString()!.Split(' ').Should().BeEquivalentTo(["mcp:read", "offline_access"]);
        tokens.TryGetProperty("refresh_token", out _).Should().BeTrue();

        await using var mcp = await McpAsync(tokens.GetProperty("access_token").GetString()!);
        var tools = await mcp.ListToolsAsync();
        tools.Should().NotBeEmpty();
        tools.Should().OnlyContain(tool => tool.ProtocolTool.Annotations!.ReadOnlyHint == true);

        var accounts = await mcp.CallToolAsync("list_accounts", new Dictionary<string, object?>());
        accounts.IsError.Should().NotBe(true);
        JsonSerializer.Serialize(accounts.StructuredContent).Should().Contain("OAuth fixture checking");

        var write = await mcp.CallToolAsync("create_category", new Dictionary<string, object?> { ["name"] = "Nope" });
        write.IsError.Should().BeTrue();
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.Categories.AnyAsync(c => c.Name == "Nope")).Should().BeFalse();
        }
    }

    [Fact]
    public async Task ReadWriteGrantListsWriteTools()
    {
        var client = await RegisterAsync(ClaudeCallback);
        var tokens = await ConnectAsync(client, ClaudeCallback, allowChanges: true);
        tokens.GetProperty("scope").GetString()!.Split(' ').Should().Contain("mcp:write");

        await using var mcp = await McpAsync(tokens.GetProperty("access_token").GetString()!);
        (await mcp.ListToolsAsync()).Should().Contain(tool => tool.Name == "create_category");
    }

    [Fact]
    public async Task ClaudeCodeLoopbackClientCanSignInAgainOnAnotherPort()
    {
        var client = await RegisterAsync("http://localhost:49152/callback");
        (await ConnectAsync(client, "http://localhost:49152/callback", allowChanges: false))
            .TryGetProperty("access_token", out _).Should().BeTrue();
        (await ConnectAsync(client, "http://localhost:51234/callback", allowChanges: false))
            .TryGetProperty("access_token", out _).Should().BeTrue();
    }

    [Fact]
    public async Task LocalAppWithItsOwnCallbackPathCanSignIn()
    {
        // OpenBot listens on 127.0.0.1 with its own path rather than /callback.
        var client = await RegisterAsync("http://127.0.0.1:28417/mcp-auth");
        (await ConnectAsync(client, "http://127.0.0.1:28417/mcp-auth", allowChanges: false))
            .TryGetProperty("access_token", out _).Should().BeTrue();
        (await ConnectAsync(client, "http://127.0.0.1:28500/mcp-auth", allowChanges: false))
            .TryGetProperty("access_token", out _).Should().BeTrue();
    }

    [Theory]
    [InlineData("http://localhost:5000/callback")]
    [InlineData("http://127.0.0.1:5000/oauth/v1/mcp/done")]
    [InlineData("http://localhost:5000/a.b_c~d-e")]
    public async Task RegistrationAcceptsPlainLoopbackPaths(string redirect)
    {
        using var http = _server.CreateClient();
        using var response = await http.PostAsJsonAsync("/oauth/register",
            new Dictionary<string, object> { ["redirect_uris"] = new[] { redirect }, ["client_name"] = "x" });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task LoopbackClientCannotSwitchToAnotherPath()
    {
        var client = await RegisterAsync("http://127.0.0.1:28417/mcp-auth");
        using var http = _server.CreateClient();
        using var response = await http.GetAsync(
            AuthorizeUrl(client, "http://127.0.0.1:28417/elsewhere", Pkce().Challenge, "state-x"));
        // OpenIddict refuses an unregistered redirect without redirecting anywhere, and no consent starts.
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Headers.Location.Should().BeNull();
        response.Headers.Contains("Set-Cookie").Should().BeFalse();
    }

    [Theory]
    [InlineData("https://evil.example/callback")]
    [InlineData("http://evil.example:5000/callback")]
    [InlineData("http://LOCALHOST:5000/callback")]
    [InlineData("http://localhost/callback")]
    [InlineData("http://localhost:5000/")]
    [InlineData("http://localhost:5000/a/../callback")]
    [InlineData("http://localhost:5000/callback?x=1")]
    [InlineData("http://localhost:5000/callback#x")]
    [InlineData("http://user@localhost:5000/callback")]
    [InlineData("http://localhost:5000/call%20back")]
    [InlineData("http://localhost:5000/callback/")]
    [InlineData("http://localhost:5000//callback")]
    [InlineData("http://localhost:5000/a%2Fb")]
    [InlineData("http://localhost:5000/%2e%2e/callback")]
    [InlineData("http://localhost:5000\\callback")]
    [InlineData("http://[::1]:5000/callback")]
    [InlineData("http://localhost:5000/a/b/c/d/e")]
    [InlineData("http://localhost:5000/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("https://claude.ai/api/mcp/auth_callback?x=1")]
    public async Task RegistrationRejectsOtherRedirects(string redirect)
    {
        using var http = _server.CreateClient();
        using var response = await http.PostAsJsonAsync("/oauth/register",
            new Dictionary<string, object> { ["redirect_uris"] = new[] { redirect }, ["client_name"] = "x" });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task RegistrationRejectsConfidentialClients()
    {
        using var http = _server.CreateClient();
        using var response = await http.PostAsJsonAsync("/oauth/register", new Dictionary<string, object>
        {
            ["redirect_uris"] = new[] { ClaudeCallback }, ["token_endpoint_auth_method"] = "client_secret_basic"
        });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ForwardedConsentLinkCannotBeApprovedInAnotherBrowser()
    {
        // Someone starts a connection for their own app and sends the consent link to the user.
        var client = await RegisterAsync(ClaudeCallback);
        var (handle, starterCookie) = await BeginAsync(client, ClaudeCallback, Pkce().Challenge, "state-1");

        // The user's browser does not hold the starter's binding cookie: nothing to see or approve.
        using var victim = await WebClientAsync();
        (await victim.PostAsJsonAsync("/api/v1/connected-apps/consent/describe", new { interaction = handle }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await victim.PostAsJsonAsync("/api/v1/connected-apps/consent/decide",
                new { interaction = handle, approve = true, allowChanges = true, accountId = _userId }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // So the starter's browser has nothing approved to finish.
        using var http = _server.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get,
            AuthorizeUrl(client, ClaudeCallback, Pkce().Challenge, "state-1") + "&mm_interaction=" + Uri.EscapeDataString(handle));
        request.Headers.Add("Cookie", starterCookie);
        using var response = await http.SendAsync(request);
        Callback(response)["code"].Should().BeNull();
    }

    [Fact]
    public async Task DecisionIsForTheAccountThePageShowed()
    {
        var client = await RegisterAsync(ClaudeCallback);
        var (handle, cookie) = await BeginAsync(client, ClaudeCallback, Pkce().Challenge, "s");
        using var web = await WebClientAsync(cookie: cookie);
        (await web.PostAsJsonAsync("/api/v1/connected-apps/consent/decide",
                new { interaction = handle, approve = true, allowChanges = false, accountId = Guid.NewGuid() }))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task OtherUsersCannotSeeOrDisconnectAGrant()
    {
        var client = await RegisterAsync(ClaudeCallback);
        var tokens = await ConnectAsync(client, ClaudeCallback, allowChanges: false);
        using var owner = await WebClientAsync();
        var id = (await owner.GetFromJsonAsync<JsonElement>("/api/v1/connected-apps"))[0].GetProperty("id").GetString();

        var other = Guid.NewGuid();
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Users.Add(new User { Id = other, Email = "other@example.test", UserName = "other", EmailConfirmed = true });
            await db.SaveChangesAsync();
        }
        using var stranger = await WebClientAsync(other);
        (await stranger.GetFromJsonAsync<JsonElement>("/api/v1/connected-apps")).GetArrayLength().Should().Be(0);
        (await stranger.DeleteAsync("/api/v1/connected-apps/" + id)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await PostMcpAsync(tokens.GetProperty("access_token").GetString()!)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ConsentContinuationCannotBeReplayedOrAltered()
    {
        var client = await RegisterAsync(ClaudeCallback);
        var pkce = Pkce();
        var (handle, cookie) = await BeginAsync(client, ClaudeCallback, pkce.Challenge, "state-1");
        var continueUrl = await DecideAsync(handle, cookie, approve: true, allowChanges: false);

        // Same browser, altered request: a different state value.
        using (var altered = await GetWithCookieAsync(continueUrl.Replace("state=state-1", "state=state-2"), cookie))
            Callback(altered)["code"].Should().BeNull();

        using (var first = await GetWithCookieAsync(continueUrl, cookie))
            Callback(first)["code"].Should().NotBeNull();

        using var second = await GetWithCookieAsync(continueUrl, cookie);
        Callback(second)["code"].Should().BeNull();
    }

    [Fact]
    public async Task DecliningReturnsAccessDeniedToTheApp()
    {
        var client = await RegisterAsync(ClaudeCallback);
        var pkce = Pkce();
        var (handle, cookie) = await BeginAsync(client, ClaudeCallback, pkce.Challenge, "state-9");
        var continueUrl = await DecideAsync(handle, cookie, approve: false, allowChanges: false);

        using var response = await GetWithCookieAsync(continueUrl, cookie);
        var callback = Callback(response);
        callback["error"].Should().Be("access_denied");
        callback["state"].Should().Be("state-9");
        callback["code"].Should().BeNull();
    }

    [Fact]
    public async Task OtherResourcesCannotBeRequested()
    {
        var client = await RegisterAsync(ClaudeCallback);
        using var http = _server.CreateClient();
        using var response = await http.GetAsync(AuthorizeUrl(client, ClaudeCallback, Pkce().Challenge, "s",
            resource: "https://other.example/api"));
        // OpenIddict refuses resources other than the registered MCP endpoint before any consent starts.
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("invalid_target");
        response.Headers.Contains("Set-Cookie").Should().BeFalse();
    }

    [Fact]
    public async Task WebSignInFromBeforeAPasswordChangeCannotApprove()
    {
        var client = await RegisterAsync(ClaudeCallback);
        var (handle, cookie) = await BeginAsync(client, ClaudeCallback, Pkce().Challenge, "s");
        var staleWebToken = await WebTokenAsync();
        await ChangeSecurityStampAsync();

        using var http = _server.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", staleWebToken);
        http.DefaultRequestHeaders.Add("Cookie", cookie);
        using var response = await http.PostAsJsonAsync("/api/v1/connected-apps/consent/decide",
            new { interaction = handle, approve = true, allowChanges = true, accountId = _userId });
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task RefreshRotatesTheRefreshToken()
    {
        var client = await RegisterAsync(ClaudeCallback);
        var tokens = await ConnectAsync(client, ClaudeCallback, allowChanges: false);

        var refreshed = await TokenAsync(new()
        {
            ["grant_type"] = "refresh_token", ["client_id"] = client,
            ["refresh_token"] = tokens.GetProperty("refresh_token").GetString()!, ["resource"] = Resource
        });
        refreshed.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await refreshed.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("refresh_token").GetString().Should().NotBe(tokens.GetProperty("refresh_token").GetString());

        await using var mcp = await McpAsync(body.GetProperty("access_token").GetString()!);
        (await mcp.ListToolsAsync()).Should().NotBeEmpty();
    }

    [Fact]
    public async Task LocalAppCanSendAnAlreadyUsedRefreshTokenAgain()
    {
        // OpenBot's pattern: it refreshes straight after sign-in, keeps the first refresh token, and
        // sends that one again when its access token runs out, long after the 30-second leeway.
        const string redirect = "http://127.0.0.1:28417/mcp-auth";
        var client = await RegisterAsync(redirect);
        var first = (await ConnectAsync(client, redirect, allowChanges: false)).GetProperty("refresh_token").GetString()!;

        (await RefreshAsync(client, first)).StatusCode.Should().Be(HttpStatusCode.OK);
        await AgeUsedRefreshTokensAsync(TimeSpan.FromHours(1));

        using var again = await RefreshAsync(client, first);
        again.StatusCode.Should().Be(HttpStatusCode.OK, await again.Content.ReadAsStringAsync());
        var body = await again.Content.ReadFromJsonAsync<JsonElement>();
        await using (var mcp = await McpAsync(body.GetProperty("access_token").GetString()!))
            (await mcp.ListToolsAsync()).Should().NotBeEmpty();
        (await RefreshAsync(client, body.GetProperty("refresh_token").GetString()!)).StatusCode.Should().Be(HttpStatusCode.OK);

        // Disconnecting still ends it, old token included.
        using var web = await WebClientAsync();
        var apps = await web.GetFromJsonAsync<JsonElement>("/api/v1/connected-apps");
        (await web.DeleteAsync("/api/v1/connected-apps/" + apps[0].GetProperty("id").GetString()))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await RefreshAsync(client, first)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task LocalAppReusingAnOldRefreshTokenAfterAPasswordChangeIsRefused()
    {
        const string redirect = "http://127.0.0.1:28417/mcp-auth";
        var client = await RegisterAsync(redirect);
        var first = (await ConnectAsync(client, redirect, allowChanges: false)).GetProperty("refresh_token").GetString()!;
        (await RefreshAsync(client, first)).StatusCode.Should().Be(HttpStatusCode.OK);
        await AgeUsedRefreshTokensAsync(TimeSpan.FromHours(1));
        // Reusable until the password changes...
        (await RefreshAsync(client, first)).StatusCode.Should().Be(HttpStatusCode.OK);

        await ChangeSecurityStampAsync();

        // ...then refused by the credential check, not by replay detection.
        using var again = await RefreshAsync(client, first);
        again.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = await again.Content.ReadFromJsonAsync<JsonElement>();
        error.GetProperty("error").GetString().Should().Be("invalid_grant");
        error.GetProperty("error_description").GetString().Should().Be("The grant is no longer valid. Connect the app again.");
    }

    [Fact]
    public async Task HostedClientReusingAnOldRefreshTokenLosesTheGrant()
    {
        var client = await RegisterAsync(ClaudeCallback);
        var first = (await ConnectAsync(client, ClaudeCallback, allowChanges: false)).GetProperty("refresh_token").GetString()!;
        using var refreshed = await RefreshAsync(client, first);
        var second = (await refreshed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("refresh_token").GetString()!;

        // Within the leeway a retry is still accepted (a lost response); after it, reuse is a replay.
        (await RefreshAsync(client, first)).StatusCode.Should().Be(HttpStatusCode.OK);
        await AgeUsedRefreshTokensAsync(TimeSpan.FromHours(1));

        (await RefreshAsync(client, first)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await RefreshAsync(client, second)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task DisconnectingStopsAccessImmediately()
    {
        var client = await RegisterAsync(ClaudeCallback);
        var tokens = await ConnectAsync(client, ClaudeCallback, allowChanges: false);
        var access = tokens.GetProperty("access_token").GetString()!;
        (await PostMcpAsync(access)).StatusCode.Should().Be(HttpStatusCode.OK);

        using var web = await WebClientAsync();
        var apps = await web.GetFromJsonAsync<JsonElement>("/api/v1/connected-apps");
        apps.GetArrayLength().Should().Be(1);
        apps[0].GetProperty("canMakeChanges").GetBoolean().Should().BeFalse();
        apps[0].GetProperty("destination").GetString().Should().Be("claude.ai");

        (await web.DeleteAsync("/api/v1/connected-apps/" + apps[0].GetProperty("id").GetString()))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await PostMcpAsync(access)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var refresh = await TokenAsync(new()
        {
            ["grant_type"] = "refresh_token", ["client_id"] = client,
            ["refresh_token"] = tokens.GetProperty("refresh_token").GetString()!
        });
        refresh.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await web.GetFromJsonAsync<JsonElement>("/api/v1/connected-apps")).GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task PasswordChangeEndsExistingGrants()
    {
        var client = await RegisterAsync(ClaudeCallback);
        var tokens = await ConnectAsync(client, ClaudeCallback, allowChanges: false);

        await ChangeSecurityStampAsync();
        await using (var scope = _server.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IConnectedAppRevoker>().RevokeAllAsync(_userId);

        (await PostMcpAsync(tokens.GetProperty("access_token").GetString()!)).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized);
        (await TokenAsync(new()
        {
            ["grant_type"] = "refresh_token", ["client_id"] = client,
            ["refresh_token"] = tokens.GetProperty("refresh_token").GetString()!
        })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PasswordChangeAloneInvalidatesRefresh()
    {
        // Even if revocation were missed, the credential version in the grant no longer matches.
        var client = await RegisterAsync(ClaudeCallback);
        var tokens = await ConnectAsync(client, ClaudeCallback, allowChanges: false);
        await ChangeSecurityStampAsync();

        (await PostMcpAsync(tokens.GetProperty("access_token").GetString()!)).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized);
        var refresh = await TokenAsync(new()
        {
            ["grant_type"] = "refresh_token", ["client_id"] = client,
            ["refresh_token"] = tokens.GetProperty("refresh_token").GetString()!
        });
        refresh.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refresh.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("invalid_grant");
    }

    [Fact]
    public async Task TokensAreNotInterchangeable()
    {
        var client = await RegisterAsync(ClaudeCallback);
        var tokens = await ConnectAsync(client, ClaudeCallback, allowChanges: true);

        // A connector token cannot call the REST API.
        using var rest = _server.CreateClient();
        rest.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", tokens.GetProperty("access_token").GetString());
        (await rest.GetAsync("/api/v1/connected-apps")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // A web sign-in token cannot call /mcp when web tokens are off.
        (await PostMcpAsync(await WebTokenAsync())).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ClientsThatDoNotAskForWriteAreOnlyOfferedRead()
    {
        var client = await RegisterAsync(ClaudeCallback);
        using var http = _server.CreateClient();
        using var begin = await http.GetAsync(AuthorizeUrl(client, ClaudeCallback, Pkce().Challenge, "s", scope: "offline_access"));
        begin.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var handle = HttpUtility.ParseQueryString(begin.Headers.Location!.Query)["interaction"]!;
        var cookie = begin.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("mm_oauth_")).Split(';')[0];

        using var web = await WebClientAsync(cookie: cookie);
        var described = await (await web.PostAsJsonAsync("/api/v1/connected-apps/consent/describe", new { interaction = handle }))
            .Content.ReadFromJsonAsync<JsonElement>();
        described.GetProperty("writeRequested").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task BearerSchemeIsCaseInsensitive()
    {
        var client = await RegisterAsync(ClaudeCallback);
        var tokens = await ConnectAsync(client, ClaudeCallback, allowChanges: false);
        using var http = _server.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""", Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("Authorization", "bearer " + tokens.GetProperty("access_token").GetString());
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        (await http.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task EachClientHasALimitedNumberOfOpenConsentRequests()
    {
        var client = await RegisterAsync(ClaudeCallback);
        for (var i = 0; i < ConsentInteractionStore.MaxLivePerClient; i++)
            await BeginAsync(client, ClaudeCallback, Pkce().Challenge, "s" + i);

        using var http = _server.CreateClient();
        using var response = await http.GetAsync(AuthorizeUrl(client, ClaudeCallback, Pkce().Challenge, "over"));
        var callback = Callback(response);
        callback["error"].Should().Be("temporarily_unavailable");
        callback["state"].Should().Be("over");
    }

    // --- helpers -------------------------------------------------------------------------------

    private async Task<string> RegisterAsync(string redirect)
    {
        using var http = _server.CreateClient();
        using var response = await http.PostAsJsonAsync("/oauth/register", new Dictionary<string, object>
        {
            ["redirect_uris"] = new[] { redirect }, ["client_name"] = "Claude",
            ["token_endpoint_auth_method"] = "none",
            ["grant_types"] = new[] { "authorization_code", "refresh_token" }, ["response_types"] = new[] { "code" }
        });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("client_id").GetString()!;
    }

    private async Task<JsonElement> ConnectAsync(string client, string redirect, bool allowChanges)
    {
        var pkce = Pkce();
        var (handle, cookie) = await BeginAsync(client, redirect, pkce.Challenge, "state-1");
        var continueUrl = await DecideAsync(handle, cookie, approve: true, allowChanges);

        using var finished = await GetWithCookieAsync(continueUrl, cookie);
        var callback = Callback(finished);
        finished.Headers.Location!.GetLeftPart(UriPartial.Path).Should().Be(redirect);
        callback["state"].Should().Be("state-1");
        var code = callback["code"];
        code.Should().NotBeNull(finished.Headers.Location!.ToString());

        var response = await TokenAsync(new()
        {
            ["grant_type"] = "authorization_code", ["client_id"] = client, ["code"] = code!,
            ["redirect_uri"] = redirect, ["code_verifier"] = pkce.Verifier, ["resource"] = Resource
        });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<(string Handle, string Cookie)> BeginAsync(string client, string redirect, string challenge, string state)
    {
        using var http = _server.CreateClient();
        using var response = await http.GetAsync(AuthorizeUrl(client, redirect, challenge, state));
        response.StatusCode.Should().Be(HttpStatusCode.Redirect, await response.Content.ReadAsStringAsync());
        var location = response.Headers.Location!;
        location.GetLeftPart(UriPartial.Path).Should().Be(Frontend + "/oauth/consent");
        // The page learns the request's server-side expiry so a resumed sign-in never outlives it.
        var expires = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(HttpUtility.ParseQueryString(location.Query)["expires"]!));
        expires.Should().BeCloseTo(DateTimeOffset.UtcNow + ConsentInteractionStore.Lifetime, TimeSpan.FromSeconds(30));
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("mm_oauth_"));
        cookie.ToLowerInvariant().Should().Contain("httponly").And.Contain("samesite=lax");
        return (HttpUtility.ParseQueryString(location.Query)["interaction"]!, cookie.Split(';')[0]);
    }

    private async Task<string> DecideAsync(string handle, string cookie, bool approve, bool allowChanges)
    {
        using var web = await WebClientAsync(cookie: cookie);
        var description = await web.PostAsJsonAsync("/api/v1/connected-apps/consent/describe", new { interaction = handle });
        description.StatusCode.Should().Be(HttpStatusCode.OK);
        var described = await description.Content.ReadFromJsonAsync<JsonElement>();
        described.GetProperty("clientName").GetString().Should().Be("Claude");
        described.GetProperty("accountEmail").GetString().Should().Be("owner@example.test");

        using var decision = await web.PostAsJsonAsync("/api/v1/connected-apps/consent/decide",
            new { interaction = handle, approve, allowChanges, accountId = described.GetProperty("accountId").GetString() });
        decision.StatusCode.Should().Be(HttpStatusCode.OK, await decision.Content.ReadAsStringAsync());
        return (await decision.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("continueUrl").GetString()!;
    }

    private async Task<HttpResponseMessage> GetWithCookieAsync(string url, string cookie)
    {
        using var http = _server.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", cookie);
        return await http.SendAsync(request);
    }

    private async Task<HttpResponseMessage> TokenAsync(Dictionary<string, string> form)
    {
        using var http = _server.CreateClient();
        return await http.PostAsync("/oauth/token", new FormUrlEncodedContent(form));
    }

    private Task<HttpResponseMessage> RefreshAsync(string client, string refreshToken) => TokenAsync(new()
    {
        ["grant_type"] = "refresh_token", ["client_id"] = client, ["refresh_token"] = refreshToken, ["resource"] = Resource
    });

    /// <summary>Moves every used refresh token's redemption back in time, past the reuse leeway.</summary>
    private async Task AgeUsedRefreshTokensAsync(TimeSpan by)
    {
        await using var scope = _server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var used = await db.Set<OpenIddictEntityFrameworkCoreToken<Guid>>()
            .Where(t => t.Type == OpenIddictConstants.TokenTypeIdentifiers.RefreshToken &&
                        t.Status == OpenIddictConstants.Statuses.Redeemed)
            .ToListAsync();
        used.Should().NotBeEmpty();
        foreach (var token in used)
            token.RedemptionDate -= by;
        await db.SaveChangesAsync();
    }

    private async Task<HttpResponseMessage> PostMcpAsync(string token)
    {
        using var http = _server.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""", Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        return await http.SendAsync(request);
    }

    private async Task<McpClient> McpAsync(string accessToken)
    {
        var http = _server.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"), TransportMode = HttpTransportMode.StreamableHttp
        }, http, ownsHttpClient: true));
    }

    private async Task<HttpClient> WebClientAsync(Guid? userId = null, string? cookie = null)
    {
        var http = _server.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await WebTokenAsync(userId));
        if (cookie is not null)
            http.DefaultRequestHeaders.Add("Cookie", cookie);
        return http;
    }

    /// <summary>A web sign-in JWT like TokenService issues, carrying the user's current credential version.</summary>
    private async Task<string> WebTokenAsync(Guid? userId = null)
    {
        var id = userId ?? _userId;
        await using var scope = _server.Services.CreateAsyncScope();
        var user = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Users.SingleAsync(u => u.Id == id);
        var token = new JwtSecurityToken(Issuer, Audience,
            [new Claim(ClaimTypes.NameIdentifier, id.ToString()),
             new Claim(CredentialVersion.ClaimType, CredentialVersion.Of(user.SecurityStamp))],
            DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(10),
            new SigningCredentials(new SymmetricSecurityKey(Encoding.ASCII.GetBytes(_key)), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private async Task ChangeSecurityStampAsync()
    {
        await using var scope = _server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var user = await db.Users.SingleAsync(u => u.Id == _userId);
        user.SecurityStamp = Guid.NewGuid().ToString();
        await db.SaveChangesAsync();
    }

    private static string AuthorizeUrl(string client, string redirect, string challenge, string state,
        string resource = Resource, string scope = "mcp:read mcp:write offline_access") =>
        "/oauth/authorize?response_type=code" +
        $"&client_id={Uri.EscapeDataString(client)}&redirect_uri={Uri.EscapeDataString(redirect)}" +
        $"&code_challenge={challenge}&code_challenge_method=S256" +
        $"&scope={Uri.EscapeDataString(scope)}" +
        $"&resource={Uri.EscapeDataString(resource)}&state={state}";

    private static System.Collections.Specialized.NameValueCollection Callback(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Redirect, response.Content.ReadAsStringAsync().Result);
        return HttpUtility.ParseQueryString(response.Headers.Location!.Query);
    }

    private static (string Verifier, string Challenge) Pkce()
    {
        var verifier = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        return (verifier, Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }
}
