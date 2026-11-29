using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Localization;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using MyMascada.Application.Common.Interfaces;

namespace MyMascada.WebAPI.Mcp;

public sealed class McpToolContext(ICurrentUserService currentUser, ISender sender)
{
    public Guid UserId => currentUser.GetUserId();
    public ISender Sender => sender;
}

internal sealed class McpInputException(string constraint) : Exception
{
    public string Constraint { get; } = constraint;
}

internal static class McpValidation
{
    public const int MaxPageSize = 100;

    public static void Require([DoesNotReturnIf(false)] bool condition, string constraint)
    {
        if (!condition)
            throw new McpInputException(constraint);
    }

    public static void Page(int page, int pageSize)
    {
        Require(pageSize is >= 1 and <= MaxPageSize, "pageSize");
        Require(page is >= 1 and <= 10000, "page");
    }

    public static void PositiveId(int? id) => Require(id is null or > 0, "positiveId");

    public static List<int> TransactionIds(int[]? ids)
    {
        Require(ids is { Length: >= 1 and <= MaxPageSize } && ids.All(id => id > 0), "transactionIds");
        return ids.Distinct().ToList();
    }

    public static T Found<T>(T? item) where T : class => item ?? throw new McpInputException("notFound");
}

internal static class McpToolRequests
{
    public static async ValueTask<CallToolResult> InvokeAsync(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next,
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken)
    {
        var services = request.Services!;
        var logger = services.GetRequiredService<ILogger<McpToolContext>>();
        var actor = services.GetRequiredService<ICurrentUserService>().GetUserId();
        var toolName = request.MatchedPrimitive is McpServerTool tool ? tool.ProtocolTool.Name : "unknown";

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await next(request, cancellationToken);
            logger.LogInformation("MCP tool {Tool} for {UserId} returned error={IsError}",
                toolName, actor, result.IsError is true);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("MCP tool {Tool} for {UserId} was canceled", toolName, actor);
            throw;
        }
        catch (McpProtocolException) when (request.MatchedPrimitive is null)
        {
            throw new McpProtocolException("Unknown tool.", McpErrorCode.InvalidParams);
        }
        catch (Exception exception)
        {
            var code = exception switch
            {
                McpInputException input => input.Constraint,
                KeyNotFoundException or UnauthorizedAccessException => "notFound",
                ArgumentException or ValidationException or JsonException => "invalidInput",
                InvalidOperationException => "invalidState",
                _ => "operationFailed"
            };

            if (code == "operationFailed")
            {
                // Exception messages can contain raw provider or financial data.
                logger.LogError("MCP tool {Tool} for {UserId} failed with {ExceptionType}",
                    toolName, actor, exception.GetType().Name);
            }
            else
            {
                logger.LogInformation("MCP tool {Tool} for {UserId} returned {ErrorCode}", toolName, actor, code);
            }

            var localizer = services.GetRequiredService<IStringLocalizerFactory>()
                .Create("Exceptions.ExceptionMessages", typeof(McpToolContext).Assembly.GetName().Name!);
            var message = localizer["mcp_" + code];
            if (message.ResourceNotFound)
                message = localizer["mcp_invalidInput"];

            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = message.Value }],
                StructuredContent = JsonSerializer.SerializeToElement(new { code, message = message.Value })
            };
        }
    }
}
