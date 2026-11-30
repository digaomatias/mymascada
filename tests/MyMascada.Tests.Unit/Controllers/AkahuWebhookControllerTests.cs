using System.Text;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.BankConnections.Commands;
using MyMascada.WebAPI.Controllers;
using NSubstitute;
using NSubstitute.ClearExtensions;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace MyMascada.Tests.Unit.Controllers;

/// <summary>
/// Akahu redelivers a webhook when it gets a non-2xx response. Work that did not finish must get a
/// retryable answer, and finished work must be acknowledged exactly once.
/// </summary>
public sealed class AkahuWebhookControllerTests : IDisposable
{
    private readonly IMediator _mediator = Substitute.For<IMediator>();
    private readonly IAkahuWebhookSignatureService _signatures = Substitute.For<IAkahuWebhookSignatureService>();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly CancellationTokenSource _stopping = new();
    private readonly IHostApplicationLifetime _lifetime = Substitute.For<IHostApplicationLifetime>();
    // A unique body per test, so the controller's process-wide replay lock never sees another test's payload.
    private readonly string _body = $$"""{"webhook_type":"TRANSACTION","webhook_code":"DEFAULT_UPDATE","item_id":"acc_{{Guid.NewGuid():N}}"}""";

    public AkahuWebhookControllerTests()
    {
        _signatures.VerifySignatureAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _lifetime.ApplicationStopping.Returns(_stopping.Token);
    }

    private Task<IActionResult> Deliver()
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(_body));
        context.Request.Headers["X-Akahu-Signature"] = "sig";
        context.Request.Headers["X-Akahu-Signing-Key"] = "1";
        var controller = new AkahuWebhookController(_mediator, _signatures, _cache,
            NullLogger<AkahuWebhookController>.Instance, _lifetime)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
        return controller.HandleWebhook();
    }

    private static int? StatusOf(IActionResult result) => (result as IStatusCodeActionResult)?.StatusCode;

    [Fact]
    public async Task WorkInterruptedByShutdownAsksAkahuToRedeliver()
    {
        _mediator.Send(Arg.Any<ProcessAkahuWebhookCommand>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _stopping.Cancel();
                return Task.FromException(new OperationCanceledException(_stopping.Token));
            });

        StatusOf(await Deliver()).Should().Be(StatusCodes.Status503ServiceUnavailable);

        // The claim was released, so the redelivery is processed rather than treated as a replay.
        _mediator.ClearSubstitute();
        StatusOf(await Deliver()).Should().Be(StatusCodes.Status200OK);
        await _mediator.Received(1).Send(Arg.Any<ProcessAkahuWebhookCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ADuplicateWhileTheFirstCopyIsProcessingIsRetriedNotDropped()
    {
        var release = new TaskCompletionSource();
        _mediator.Send(Arg.Any<ProcessAkahuWebhookCommand>(), Arg.Any<CancellationToken>()).Returns(_ => release.Task);

        var first = Deliver();
        StatusOf(await Deliver()).Should().Be(StatusCodes.Status503ServiceUnavailable);

        release.SetResult();
        StatusOf(await first).Should().Be(StatusCodes.Status200OK);

        // Once the first copy finished, a redelivery is acknowledged without processing it again.
        StatusOf(await Deliver()).Should().Be(StatusCodes.Status200OK);
        await _mediator.Received(1).Send(Arg.Any<ProcessAkahuWebhookCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AFailedDeliveryIsAcknowledgedButCanBeProcessedAgain()
    {
        _mediator.Send(Arg.Any<ProcessAkahuWebhookCommand>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("boom"));

        StatusOf(await Deliver()).Should().Be(StatusCodes.Status200OK);

        _mediator.ClearSubstitute();
        StatusOf(await Deliver()).Should().Be(StatusCodes.Status200OK);
        await _mediator.Received(1).Send(Arg.Any<ProcessAkahuWebhookCommand>(), Arg.Any<CancellationToken>());
    }

    public void Dispose()
    {
        _cache.Dispose();
        _stopping.Dispose();
    }
}
