using System.ComponentModel;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.Rules.Commands;
using MyMascada.Application.Features.Rules.DTOs;
using MyMascada.Domain.Entities;
using MyMascada.Domain.Enums;

namespace MyMascada.WebAPI.Mcp;

public sealed class RuleTools(McpToolContext context, ICategorizationRuleRepository rules, ICategoryRepository categories)
{
    [McpServerTool(Name = "list_rules", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false,
        UseStructuredContent = true)]
    [Description("List personal categorization rules in priority order, including inactive drafts by default.")]
    public async Task<McpPage<McpRule>> ListAsync(bool includeInactive = true, int page = 1, int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        McpValidation.Page(page, pageSize);
        var rows = await rules.GetPageAsync(context.UserId, includeInactive, (page - 1) * pageSize,
            pageSize + 1, cancellationToken);
        return new(rows.Take(pageSize).Select(McpRule.From).ToArray(), page, pageSize, rows.Count > pageSize);
    }

    [McpServerTool(Name = "create_rule", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Create a personal categorization rule. Rules default to inactive. Use test_rule to preview a draft or saved rule before enabling it. Advanced conditions replace the legacy pattern and cannot be combined with minAmount, maxAmount or accountTypes. Amount conditions use absolute amounts with a decimal point, such as 1000.50.")]
    public async Task<McpRule> CreateAsync(McpRuleFields rule, CancellationToken cancellationToken)
    {
        var command = await BuildCommandAsync(rule, cancellationToken);
        return McpRule.From(await context.Sender.Send(command, cancellationToken));
    }

    [McpServerTool(Name = "update_rule", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Replace an owned rule and its complete conditions. Pass isActive=true to enable a tested rule for future automatic categorization.")]
    public async Task<McpRule> UpdateAsync(int ruleId, McpRuleFields rule, CancellationToken cancellationToken)
    {
        McpValidation.PositiveId(ruleId);
        var existing = McpValidation.Found(await rules.GetRuleByIdAsync(ruleId, context.UserId, cancellationToken));
        // Patterns already saved on this rule may predate NonBacktracking validation; keeping them unchanged is allowed.
        var storedPatterns = existing.Conditions.Where(c => !c.IsDeleted).Select(c => c.Value)
            .Append(existing.Pattern).ToHashSet(StringComparer.Ordinal);
        var command = await BuildCommandAsync(rule, cancellationToken, storedPatterns);
        var updated = await context.Sender.Send(new UpdateRuleCommand
        {
            RuleId = ruleId, UserId = command.UserId, Name = command.Name, Description = command.Description,
            CategoryId = command.CategoryId, Type = command.Type, Pattern = command.Pattern, Logic = command.Logic,
            IsActive = command.IsActive, IsCaseSensitive = command.IsCaseSensitive, Priority = command.Priority,
            MinAmount = command.MinAmount, MaxAmount = command.MaxAmount, AccountTypes = command.AccountTypes,
            Conditions = command.Conditions.Select(c => new UpdateRuleConditionDto
            {
                Field = c.Field, Operator = c.Operator, Value = c.Value, IsCaseSensitive = c.IsCaseSensitive,
                Order = c.Order
            }).ToList()
        }, cancellationToken);
        return McpRule.From(updated);
    }

    [McpServerTool(Name = "test_rule", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Preview exactly one saved rule ID or unsaved draft against a bounded sample of recent accessible non-transfer transactions. Returns matches without persisting a draft or changing transactions.")]
    public async Task<McpRulePreview> TestAsync(int? ruleId = null, McpRuleFields? draft = null, int maxResults = 25,
        CancellationToken cancellationToken = default)
    {
        McpValidation.Require((ruleId is null) != (draft is null), "rulePreview");
        McpValidation.PositiveId(ruleId);
        McpValidation.Page(1, maxResults);
        var command = draft is null ? null : await BuildCommandAsync(draft, cancellationToken);
        var result = await context.Sender.Send(new TestRuleCommand
        {
            UserId = context.UserId, RuleId = ruleId.GetValueOrDefault(), Draft = command, MaxResults = maxResults
        }, cancellationToken);

        return new(result.RuleId > 0 ? result.RuleId : null, result.RuleName, result.TestedAt,
            Math.Min(maxResults * 10, 500), result.TotalMatches, result.MatchingTransactions);
    }

    private async Task<CreateRuleCommand> BuildCommandAsync(McpRuleFields? rule, CancellationToken cancellationToken,
        IReadOnlySet<string>? storedPatterns = null)
    {
        McpValidation.Require(rule is not null, "invalidInput");
        McpValidation.Require(!string.IsNullOrWhiteSpace(rule!.Name) && rule.Name.Trim().Length <= 100, "name");
        McpValidation.Require(rule.Description is null || rule.Description.Length <= 500, "description");
        McpValidation.PositiveId(rule.CategoryId);
        McpValidation.Require(Enum.IsDefined(rule.Type) && Enum.IsDefined(rule.Logic), "invalidInput");
        McpValidation.Require(rule.MinAmount is null or >= 0 && rule.MaxAmount is null or >= 0 &&
            (rule.MinAmount is null || rule.MaxAmount is null || rule.MinAmount <= rule.MaxAmount), "absoluteAmountRange");
        McpValidation.Require(rule.AccountTypes is null ||
            (rule.AccountTypes.Length <= 20 && rule.AccountTypes.All(t => Enum.IsDefined(t))), "invalidInput");
        McpValidation.Require(rule.Conditions is null || rule.Conditions.Length <= 20, "ruleConditions");
        McpValidation.Require(rule.Pattern is null || rule.Pattern.Length <= 500, "rulePattern");
        var conditions = rule.Conditions ?? [];
        // Advanced conditions replace the legacy filters during matching, so those filters would be silently ignored.
        McpValidation.Require(conditions.Length == 0 ||
            (rule.MinAmount is null && rule.MaxAmount is null && rule.AccountTypes is not { Length: > 0 }), "ruleConditions");
        if (conditions.Length == 0)
        {
            McpValidation.Require(!string.IsNullOrWhiteSpace(rule.Pattern), "rulePattern");
            if (rule.Type == RuleType.Regex && storedPatterns?.Contains(rule.Pattern!) != true)
                ValidateRegex(rule.Pattern!);
        }

        foreach (var condition in conditions)
        {
            McpValidation.Require(condition is not null && Enum.IsDefined(condition.Field) &&
                Enum.IsDefined(condition.Operator) && !string.IsNullOrWhiteSpace(condition.Value) &&
                condition.Value.Length <= 500, "ruleConditions");
            if (condition!.Operator == RuleConditionOperator.Regex && storedPatterns?.Contains(condition.Value) != true)
                ValidateRegex(condition.Value);
            McpValidation.Require(condition.Field != RuleConditionField.Amount ||
                condition.Operator == RuleConditionOperator.Regex || IsPlainAmount(condition.Value), "ruleConditions");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var userId = context.UserId;
        McpValidation.Require(await categories.ExistsAsync(rule.CategoryId, userId), "categoryUnavailable");
        return new CreateRuleCommand
        {
            UserId = userId, Name = rule.Name.Trim(), Description = rule.Description, CategoryId = rule.CategoryId,
            Type = rule.Type, Pattern = rule.Pattern ?? "", Logic = rule.Logic, IsActive = rule.IsActive,
            IsCaseSensitive = rule.IsCaseSensitive, Priority = rule.Priority, MinAmount = rule.MinAmount,
            MaxAmount = rule.MaxAmount, AccountTypes = rule.AccountTypes is { Length: > 0 }
                ? string.Join(',', rule.AccountTypes.Distinct())
                : null,
            Conditions = conditions.Select((c, index) => new CreateRuleConditionDto
            {
                Field = c.Field, Operator = c.Operator, Value = c.Value,
                IsCaseSensitive = c.IsCaseSensitive, Order = index
            }).ToList()
        };
    }

    private static bool IsPlainAmount(string value) =>
        Regex.IsMatch(value, @"^\d{1,15}(\.\d{1,2})?$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    private static void ValidateRegex(string pattern)
    {
        try
        {
            _ = new Regex(pattern, RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new McpInputException("rulePattern");
        }
    }
}

public sealed record McpRuleFields(
    string Name, int CategoryId, string? Pattern = null, RuleType Type = RuleType.Contains,
    string? Description = null, RuleLogic Logic = RuleLogic.All, bool IsActive = false, bool IsCaseSensitive = false,
    int Priority = 0, decimal? MinAmount = null, decimal? MaxAmount = null, AccountType[]? AccountTypes = null,
    McpRuleCondition[]? Conditions = null);

public sealed record McpRuleCondition(
    RuleConditionField Field, RuleConditionOperator Operator, string Value, bool IsCaseSensitive = false);

public sealed record McpRule(
    int Id, string Name, string? Description, int CategoryId, string CategoryName, RuleType Type,
    string Pattern, RuleLogic Logic, bool IsActive, bool IsCaseSensitive, int Priority,
    decimal? MinAmount, decimal? MaxAmount, string? AccountTypes, IReadOnlyList<McpRuleCondition> Conditions)
{
    internal static McpRule From(CategorizationRule rule) => new(
        rule.Id, rule.Name, rule.Description, rule.CategoryId, rule.Category?.Name ?? "", rule.Type,
        rule.Pattern, rule.Logic, rule.IsActive, rule.IsCaseSensitive, rule.Priority, rule.MinAmount,
        rule.MaxAmount, rule.AccountTypes, rule.Conditions.OrderBy(c => c.Order)
            .Select(c => new McpRuleCondition(c.Field, c.Operator, c.Value, c.IsCaseSensitive)).ToArray());

    internal static McpRule From(CategorizationRuleDto rule) => new(
        rule.Id, rule.Name, rule.Description, rule.CategoryId, rule.CategoryName, rule.Type,
        rule.Pattern, rule.Logic, rule.IsActive, rule.IsCaseSensitive, rule.Priority, rule.MinAmount,
        rule.MaxAmount, rule.AccountTypes, rule.Conditions.OrderBy(c => c.Order)
            .Select(c => new McpRuleCondition(c.Field, c.Operator, c.Value, c.IsCaseSensitive)).ToArray());
}

public sealed record McpRulePreview(int? RuleId, string RuleName, DateTime TestedAt, int SampleLimit,
    int ReturnedMatches, IReadOnlyList<MatchingTransactionDto> Transactions);
