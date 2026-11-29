using System.ComponentModel;
using ModelContextProtocol.Server;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.Budgets.Commands;
using MyMascada.Application.Features.Budgets.DTOs;
using MyMascada.Application.Features.Budgets.Queries;
using MyMascada.Application.Features.Goals.Commands;
using MyMascada.Application.Features.Goals.DTOs;
using MyMascada.Application.Features.Goals.Queries;
using MyMascada.Application.Features.Reports.DTOs;
using MyMascada.Application.Features.Reports.Queries;
using MyMascada.Application.Features.UpcomingBills.DTOs;
using MyMascada.Application.Features.UpcomingBills.Queries;

namespace MyMascada.WebAPI.Mcp;

[McpServerToolType]
public sealed class InsightTools(McpToolContext context, IAccountRepository accounts)
{
    [McpServerTool(Name = "get_monthly_summary", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Summarize one UTC calendar month across accessible accounts in the requested currency. Income and expense totals are positive magnitudes and exclude transfers.")]
    public async Task<CurrencyReport<MonthlySummaryDto>> GetMonthlySummary(
        [Description("Account currency code, for example NZD.")] string currency,
        [Description("Calendar year, from 1900 to 3000.")] int year,
        [Description("Calendar month, from 1 to 12.")] int month,
        CancellationToken cancellationToken)
    {
        var code = CurrencyCode(currency);
        McpValidation.Require(year is >= 1900 and <= 3000 && month is >= 1 and <= 12, "period");
        var summary = await context.Sender.Send(new GetMonthlySummaryQuery
        {
            UserId = context.UserId,
            Year = year,
            Month = month,
            Currency = code
        }, cancellationToken);

        return new CurrencyReport<MonthlySummaryDto>(code, summary);
    }

    [McpServerTool(Name = "get_cashflow_history", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Get monthly income, expense and net cash flow in one currency across accessible accounts. Includes the current UTC month. Expenses are positive magnitudes and transfers are excluded.")]
    public async Task<CurrencyReport<CashflowHistoryDto>> GetCashflowHistory(
        [Description("Account currency code, for example NZD.")] string currency,
        CancellationToken cancellationToken,
        [Description("Number of months, from 1 to 24.")] int months = 7)
    {
        var code = CurrencyCode(currency);
        McpValidation.Require(months is >= 1 and <= 24, "period");
        var history = await context.Sender.Send(new GetCashflowHistoryQuery
        {
            UserId = context.UserId,
            Months = months,
            Currency = code
        }, cancellationToken);

        return new CurrencyReport<CashflowHistoryDto>(code, history);
    }

    [McpServerTool(Name = "get_category_trends", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Get spending trends for categorized expenses in one currency across accessible accounts, excluding transfers. Dates select whole UTC months. Period totals cover all matching categories, with the top categories listed separately.")]
    public async Task<CurrencyReport<CategoryTrendsResponseDto>> GetCategoryTrends(
        [Description("Account currency code, for example NZD.")] string currency,
        CancellationToken cancellationToken,
        [Description("First UTC calendar month, supplied as YYYY-MM-DD. Defaults to 11 months before the end month.")]
        DateOnly? startDate = null,
        [Description("Last UTC calendar month, supplied as YYYY-MM-DD. Defaults to the current month.")]
        DateOnly? endDate = null,
        [Description("Optional category IDs to include, at most 100.")] int[]? categoryIds = null,
        [Description("Maximum number of categories to return, from 1 to 100.")] int limit = 20)
    {
        var code = CurrencyCode(currency);
        var end = endDate ?? DateOnly.FromDateTime(DateTime.UtcNow);
        McpValidation.Require(end.Year is >= 1900 and <= 3000, "period");
        var start = startDate ?? end.AddMonths(-11);
        var monthCount = (end.Year - start.Year) * 12 + end.Month - start.Month + 1;
        McpValidation.Require(start.Year is >= 1900 and <= 3000 && start <= end && monthCount <= 24, "period");
        McpValidation.Require(categoryIds is null ||
            (categoryIds.Length <= McpValidation.MaxPageSize && categoryIds.All(id => id > 0)), "invalidInput");
        McpValidation.Page(1, limit);

        var trends = await context.Sender.Send(new GetCategoryTrendsQuery
        {
            UserId = context.UserId,
            StartDate = start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            EndDate = end.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            CategoryIds = categoryIds?.Distinct().ToList(),
            Limit = limit,
            Currency = code
        }, cancellationToken);

        return new CurrencyReport<CategoryTrendsResponseDto>(code, trends);
    }

    [McpServerTool(Name = "get_upcoming_bills", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Predict recurring bills in the requested currency from six months of accessible transaction history. Dates and amounts are estimates. The expected total covers all result pages.")]
    public async Task<UpcomingBillsPage> GetUpcomingBills(
        [Description("Account currency code, for example NZD.")] string currency,
        CancellationToken cancellationToken,
        [Description("Number of days ahead, from 1 to 30.")] int daysAhead = 7,
        [Description("One-based page number.")] int page = 1,
        [Description("Bills per page, from 1 to 100.")] int pageSize = 25)
    {
        var code = CurrencyCode(currency);
        McpValidation.Require(daysAhead is >= 1 and <= 30, "period");
        McpValidation.Page(page, pageSize);
        var response = await context.Sender.Send(new GetUpcomingBillsQuery
        {
            UserId = context.UserId,
            DaysAhead = daysAhead,
            Currency = code
        }, cancellationToken);

        var offset = checked((page - 1) * pageSize);
        return new UpcomingBillsPage(code, daysAhead, response.TotalBillsCount,
            response.TotalExpectedAmount, response.Bills.Skip(offset).Take(pageSize).ToArray(),
            page, pageSize, (long)offset + pageSize < response.TotalBillsCount);
    }

    [McpServerTool(Name = "list_budgets", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("List owned budgets with spending progress, ordered by most recent period. Progress requires that accessible accounts use at most one currency. Budget allocations have no stored currency.")]
    public async Task<BudgetPage> ListBudgets(
        CancellationToken cancellationToken,
        bool includeInactive = false,
        [Description("One-based page number.")] int page = 1,
        [Description("Budgets per page, from 1 to 100.")] int pageSize = 25)
    {
        McpValidation.Page(page, pageSize);
        var spendingCurrency = await GetBudgetSpendingCurrency(cancellationToken);
        var budgets = (await context.Sender.Send(new GetBudgetsQuery
        {
            UserId = context.UserId,
            IncludeInactive = includeInactive,
            SpendingCurrency = spendingCurrency,
            Offset = checked((page - 1) * pageSize),
            Limit = pageSize + 1
        }, cancellationToken)).ToArray();

        return new BudgetPage(spendingCurrency, budgets.Take(pageSize).ToArray(), page, pageSize,
            budgets.Length > pageSize);
    }

    [McpServerTool(Name = "get_budget", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Get progress for an owned budget. Totals cover the entire budget while category allocations are paginated. Progress requires that accessible accounts use at most one currency. Budget allocations have no stored currency.")]
    public async Task<BudgetProgress> GetBudget(
        int budgetId,
        CancellationToken cancellationToken,
        [Description("One-based page number for category allocations.")] int page = 1,
        [Description("Category allocations per page, from 1 to 100.")] int pageSize = 25)
    {
        McpValidation.PositiveId(budgetId);
        McpValidation.Page(page, pageSize);
        var spendingCurrency = await GetBudgetSpendingCurrency(cancellationToken);
        var budget = McpValidation.Found(await context.Sender.Send(new GetBudgetQuery
        {
            UserId = context.UserId,
            BudgetId = budgetId,
            SpendingCurrency = spendingCurrency
        }, cancellationToken));

        var offset = checked((page - 1) * pageSize);
        var totalCategories = budget.Categories.Count;
        budget.Categories = budget.Categories.Skip(offset).Take(pageSize).ToList();
        return new BudgetProgress(spendingCurrency, budget, page, pageSize, totalCategories,
            (long)offset + pageSize < totalCategories);
    }

    [McpServerTool(Name = "list_goals", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("List owned goals and their progress. Currency is supplied for accessible linked accounts. Goals without an account have no stored currency.")]
    public async Task<McpPage<GoalProgress>> ListGoals(
        CancellationToken cancellationToken,
        bool includeCompleted = false,
        [Description("One-based page number.")] int page = 1,
        [Description("Goals per page, from 1 to 100.")] int pageSize = 25)
    {
        McpValidation.Page(page, pageSize);
        var goals = (await context.Sender.Send(new GetGoalsQuery
        {
            UserId = context.UserId,
            IncludeCompleted = includeCompleted,
            Offset = checked((page - 1) * pageSize),
            Limit = pageSize + 1
        }, cancellationToken)).ToArray();

        var items = goals.Take(pageSize).Select(goal => new GoalProgress(
            goal.Id, goal.Name, goal.Description, goal.GoalType, goal.Status, goal.Deadline, goal.DaysRemaining,
            goal.TargetAmount, goal.ProgressAvailable ? goal.CurrentAmount : null,
            goal.ProgressAvailable ? goal.RemainingAmount : null,
            goal.ProgressAvailable ? goal.ProgressPercentage : null,
            goal.LinkedAccountCurrency, goal.LinkedAccountName, goal.ProgressAvailable)).ToArray();

        return new McpPage<GoalProgress>(items, page, pageSize, goals.Length > pageSize);
    }

    [McpServerTool(Name = "get_goal", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Get progress for one owned goal. Progress derived from a linked account is available while the account can be accessed. Goals without an account have no stored currency.")]
    public async Task<GoalProgress> GetGoal(int goalId, CancellationToken cancellationToken)
    {
        McpValidation.PositiveId(goalId);
        var goal = McpValidation.Found(await context.Sender.Send(new GetGoalQuery
        {
            UserId = context.UserId,
            GoalId = goalId
        }, cancellationToken));

        return MapGoal(goal);
    }

    [McpServerTool(Name = "update_budget", ReadOnly = false, Destructive = true,
        Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Update an owned budget's name, description, or recurrence. Budget progress requires that accessible accounts use at most one currency.")]
    public async Task<BudgetUpdateReceipt> UpdateBudget(
        int budgetId, BudgetMetadataUpdate update, CancellationToken cancellationToken)
    {
        McpValidation.PositiveId(budgetId);
        McpValidation.Require(update is not null &&
            (update.Name != null || update.Description != null || update.IsRecurring.HasValue), "invalidInput");
        ValidateMetadata(update!.Name, update.Description);
        var spendingCurrency = await GetBudgetSpendingCurrency(cancellationToken);
        var result = await context.Sender.Send(new UpdateBudgetCommand
        {
            UserId = context.UserId,
            BudgetId = budgetId,
            Name = update.Name,
            Description = update.Description,
            IsRecurring = update.IsRecurring,
            SpendingCurrency = spendingCurrency
        }, cancellationToken);

        return new BudgetUpdateReceipt(result.Id, result.Name, result.Description, result.IsRecurring, result.Status);
    }

    [McpServerTool(Name = "update_budget_category", ReadOnly = false, Destructive = true,
        Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Update one allocation on an owned budget. To change the allocation amount, supply the same currency used by the accessible accounts. Budget allocations have no stored currency.")]
    public async Task<BudgetAllocationChange> UpdateBudgetCategory(
        int budgetId, int categoryId, BudgetAllocationUpdate update, CancellationToken cancellationToken)
    {
        McpValidation.PositiveId(budgetId);
        McpValidation.PositiveId(categoryId);
        McpValidation.Require(update is not null &&
            (update.BudgetedAmount.HasValue || update.AllowRollover.HasValue || update.CarryOverspend.HasValue ||
             update.IncludeSubcategories.HasValue || update.Notes != null), "invalidInput");
        McpValidation.Require(update!.Notes is null || update.Notes.Length <= 500, "description");
        var spendingCurrency = await GetBudgetSpendingCurrency(cancellationToken);
        McpValidation.Require(spendingCurrency != null, "currencyUnavailable");

        if (update.BudgetedAmount is { } amount)
        {
            RequireAmount(amount, allowZero: true);
            McpValidation.Require(CurrencyCode(update.Currency) == spendingCurrency, "currencyUnavailable");
        }

        var result = await context.Sender.Send(new UpdateBudgetCategoryCommand
        {
            UserId = context.UserId,
            BudgetId = budgetId,
            CategoryId = categoryId,
            BudgetedAmount = update.BudgetedAmount,
            AllowRollover = update.AllowRollover,
            CarryOverspend = update.CarryOverspend,
            IncludeSubcategories = update.IncludeSubcategories,
            Notes = update.Notes,
            SpendingCurrency = spendingCurrency
        }, cancellationToken);

        var updatedCategory = result.Categories.Single(category => category.CategoryId == categoryId);
        return new BudgetAllocationChange(spendingCurrency!, updatedCategory);
    }

    [McpServerTool(Name = "update_goal", ReadOnly = false, Destructive = true,
        Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Update an owned goal's name, description, deadline, or target. Changing the target requires the currency of an accessible linked account.")]
    public async Task<GoalProgress> UpdateGoal(int goalId, GoalMetadataUpdate update, CancellationToken cancellationToken)
    {
        McpValidation.PositiveId(goalId);
        McpValidation.Require(update is not null &&
            (update.Name != null || update.Description != null || update.Deadline.HasValue ||
             update.TargetAmount.HasValue), "invalidInput");
        ValidateMetadata(update!.Name, update.Description);
        McpValidation.Require(update.Deadline is not { } deadline || deadline.Year is >= 1900 and <= 3000, "period");
        var expectedCurrency = update.TargetAmount.HasValue ? CurrencyCode(update.Currency) : null;
        if (update.TargetAmount is { } amount)
        {
            RequireAmount(amount, allowZero: false);
        }

        var goal = await context.Sender.Send(new UpdateGoalCommand
        {
            GoalId = goalId,
            UserId = context.UserId,
            Name = update.Name,
            Description = update.Description,
            Deadline = update.Deadline?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            TargetAmount = update.TargetAmount,
            ExpectedTargetCurrency = expectedCurrency
        }, cancellationToken);
        return MapGoal(goal);
    }

    private static GoalProgress MapGoal(GoalDetailDto goal) => new(
        goal.Id, goal.Name, goal.Description, goal.GoalType, goal.Status, goal.Deadline, goal.DaysRemaining,
        goal.TargetAmount, goal.ProgressAvailable ? goal.CurrentAmount : null,
        goal.ProgressAvailable ? goal.RemainingAmount : null,
        goal.ProgressAvailable ? goal.ProgressPercentage : null,
        goal.LinkedAccountCurrency, goal.LinkedAccountName, goal.ProgressAvailable);

    private static void ValidateMetadata(string? name, string? description)
    {
        McpValidation.Require(name is null || name.Trim().Length is >= 1 and <= 100, "name");
        McpValidation.Require(description is null || description.Length <= 500, "description");
    }

    private static void RequireAmount(decimal amount, bool allowZero)
    {
        McpValidation.Require(
            amount >= (allowZero ? 0m : 0.01m) && amount <= 9_999_999_999_999_999.99m &&
            decimal.Round(amount, 2) == amount, "amount");
    }

    private async Task<string?> GetBudgetSpendingCurrency(CancellationToken cancellationToken)
    {
        var currencies = await accounts.GetAccessibleCurrenciesAsync(context.UserId, cancellationToken);
        var currency = currencies.FirstOrDefault();
        McpValidation.Require(currencies.Count == 0 ||
            (currencies.Count == 1 && IsCurrencyCode(currency)), "currencyUnavailable");
        return currency;
    }

    private static string CurrencyCode(string? currency)
    {
        McpValidation.Require(IsCurrencyCode(currency), "currency");
        return currency!.ToUpperInvariant();
    }

    private static bool IsCurrencyCode(string? currency) =>
        currency is { Length: 3 } && currency.All(char.IsAsciiLetter);
}

public sealed record CurrencyReport<T>(string Currency, T Report);

public sealed record UpcomingBillsPage(
    string Currency, int DaysAhead, int TotalBillsCount, decimal TotalExpectedAmount,
    IReadOnlyList<UpcomingBillDto> Items, int Page, int PageSize, bool HasNextPage);

public sealed record BudgetPage(
    string? SpendingCurrency, IReadOnlyList<BudgetSummaryDto> Items, int Page, int PageSize, bool HasNextPage);

public sealed record BudgetProgress(
    string? SpendingCurrency, BudgetDetailDto Budget, int Page, int PageSize, int CategoryCount, bool HasNextPage);

public sealed record GoalProgress(
    int Id, string Name, string? Description, string GoalType, string Status, DateTime? Deadline,
    int? DaysRemaining, decimal TargetAmount, decimal? CurrentAmount, decimal? RemainingAmount,
    decimal? ProgressPercentage, string? Currency, string? LinkedAccountName, bool ProgressAvailable);

public sealed record BudgetMetadataUpdate(string? Name = null, string? Description = null, bool? IsRecurring = null);

public sealed record BudgetUpdateReceipt(int Id, string Name, string? Description, bool IsRecurring, string Status);

public sealed record BudgetAllocationUpdate(
    decimal? BudgetedAmount = null, string? Currency = null, bool? AllowRollover = null,
    bool? CarryOverspend = null, bool? IncludeSubcategories = null, string? Notes = null);

public sealed record BudgetAllocationChange(string SpendingCurrency, BudgetCategoryProgressDto Allocation);

public sealed record GoalMetadataUpdate(
    string? Name = null, string? Description = null, DateOnly? Deadline = null,
    decimal? TargetAmount = null, string? Currency = null);
