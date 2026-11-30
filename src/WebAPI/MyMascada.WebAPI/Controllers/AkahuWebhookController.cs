using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Asp.Versioning;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.BankConnections.Commands;
using MyMascada.Application.Features.BankConnections.DTOs;

namespace MyMascada.WebAPI.Controllers;

// Akahu delivers to /api/v1/webhooks/akahu, which had no route, so the global
// fallback authorization policy rejected every delivery with 401. The
// /api -> /api/v1 rewrite in Program.cs cannot help: endpoint routing runs
// before it. Keep the unversioned route too, whichever URL Akahu is given.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/webhooks/akahu")]
[Route("api/latest/webhooks/akahu")]
[Route("api/webhooks/akahu")]
[AllowAnonymous]
public class AkahuWebhookController : ControllerBase
{
    private readonly IMediator _mediator;
    private readonly IAkahuWebhookSignatureService _signatureService;
    private readonly IMemoryCache _cache;
    private readonly ILogger<AkahuWebhookController> _logger;
    private readonly IHostApplicationLifetime _lifetime;

    private const string ReplayCachePrefix = "akahu_webhook_";
    private static readonly TimeSpan ReplayWindow = TimeSpan.FromHours(24);
    private static readonly SemaphoreSlim ReplayLock = new(1, 1);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    public AkahuWebhookController(
        IMediator mediator,
        IAkahuWebhookSignatureService signatureService,
        IMemoryCache cache,
        ILogger<AkahuWebhookController> logger,
        IHostApplicationLifetime lifetime)
    {
        _mediator = mediator;
        _signatureService = signatureService;
        _cache = cache;
        _logger = logger;
        _lifetime = lifetime;
    }

    [HttpPost]
    public async Task<IActionResult> HandleWebhook()
    {
        // Read raw body first — needed for signature verification
        string body;
        using (var reader = new StreamReader(HttpContext.Request.Body))
        {
            body = await reader.ReadToEndAsync();
        }

        // Extract signature headers
        var signature = Request.Headers["X-Akahu-Signature"].FirstOrDefault();
        var signingKeyId = Request.Headers["X-Akahu-Signing-Key"].FirstOrDefault();

        if (string.IsNullOrEmpty(signature) || string.IsNullOrEmpty(signingKeyId))
        {
            _logger.LogWarning("Akahu webhook received without signature headers");
            return BadRequest();
        }

        // Verify signature
        var isValid = await _signatureService.VerifySignatureAsync(body, signature, signingKeyId);
        if (!isValid)
        {
            _logger.LogWarning("Akahu webhook signature verification failed for key {KeyId}", signingKeyId);
            return BadRequest();
        }

        // Replay protection — hash the body to detect duplicate deliveries
        var bodyHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
        var cacheKey = ReplayCachePrefix + bodyHash;

        // Claim the payload under the lock, then process it outside the lock, so a slow sync
        // doesn't hold up unrelated deliveries. A copy that arrives while the first is still
        // processing gets 503, so Akahu retries it later: by then the first copy has either
        // finished (the retry is acknowledged) or failed and released its claim (the retry runs).
        await ReplayLock.WaitAsync(HttpContext.RequestAborted);
        try
        {
            if (_cache.TryGetValue(cacheKey, out bool processed))
            {
                if (processed)
                {
                    _logger.LogWarning("Akahu webhook replay detected, ignoring duplicate payload");
                    return Ok();
                }

                _logger.LogInformation("Akahu webhook duplicate arrived while the first copy is processing; asking Akahu to retry");
                return StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            _cache.Set(cacheKey, false, ReplayWindow);
        }
        finally
        {
            ReplayLock.Release();
        }

        // Parse and process — always return 200 to prevent Akahu retries
        try
        {
            var payload = JsonSerializer.Deserialize<AkahuWebhookPayload>(body, JsonOptions);
            if (payload == null)
            {
                _logger.LogWarning("Failed to deserialize Akahu webhook payload");
                _cache.Set(cacheKey, true, ReplayWindow);
                return Ok();
            }

            _logger.LogInformation("Akahu webhook received: {Type}/{Code}", payload.WebhookType, payload.WebhookCode);

            // Keep going if Akahu stops waiting: a sync can outlast its timeout. Stop only on shutdown.
            await _mediator.Send(new ProcessAkahuWebhookCommand(payload), _lifetime.ApplicationStopping);

            _cache.Set(cacheKey, true, ReplayWindow);
        }
        catch (OperationCanceledException) when (_lifetime.ApplicationStopping.IsCancellationRequested)
        {
            // Shutdown interrupted the work: release the claim and ask Akahu to deliver it again.
            _cache.Remove(cacheKey);
            _logger.LogWarning("Akahu webhook processing interrupted by shutdown; asking Akahu to retry");
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception ex)
        {
            // Only a payload that was fully processed counts as seen.
            _cache.Remove(cacheKey);
            // Log but don't throw — return 200 to prevent Akahu from retrying
            _logger.LogError(ex, "Error processing Akahu webhook");
        }

        return Ok();
    }
}
