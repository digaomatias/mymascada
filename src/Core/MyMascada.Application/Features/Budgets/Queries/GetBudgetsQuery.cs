using MediatR;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.Budgets.DTOs;
using MyMascada.Application.Features.Budgets.Services;
using MyMascada.Domain.Enums;

namespace MyMascada.Application.Features.Budgets.Queries;

public class GetBudgetsQuery : IRequest<IEnumerable<BudgetSummaryDto>>
{
    public Guid UserId { get; set; }
    public bool IncludeInactive { get; set; } = false;
    public bool OnlyCurrentPeriod { get; set; } = false;
    public string? SpendingCurrency { get; set; }
    public int Offset { get; set; }
    public int? Limit { get; set; }
}

public class GetBudgetsQueryHandler : IRequestHandler<GetBudgetsQuery, IEnumerable<BudgetSummaryDto>>
{
    private readonly IBudgetRepository _budgetRepository;
    private readonly IBudgetCalculationService _calculationService;

    public GetBudgetsQueryHandler(
        IBudgetRepository budgetRepository,
        IBudgetCalculationService calculationService)
    {
        _budgetRepository = budgetRepository;
        _calculationService = calculationService;
    }

    public async Task<IEnumerable<BudgetSummaryDto>> Handle(GetBudgetsQuery request, CancellationToken cancellationToken)
    {
        // The paged path filters in SQL; the current-period check is domain logic, so it uses the full path below.
        if (request.Limit is { } limit && !request.OnlyCurrentPeriod)
        {
            var page = await _budgetRepository.GetBudgetPageAsync(request.UserId,
                request.IncludeInactive, request.Offset, limit, cancellationToken);
            var pageSummaries = new List<BudgetSummaryDto>(page.Count);
            foreach (var budget in page)
            {
                pageSummaries.Add(await _calculationService.ToBudgetSummaryAsync(
                    budget, request.UserId, cancellationToken, request.SpendingCurrency));
            }
            return pageSummaries;
        }

        var budgets = await _budgetRepository.GetBudgetsForUserAsync(request.UserId, cancellationToken);

        // Filter by active status — exclude Cancelled by default, include Completed only when requested
        if (!request.IncludeInactive)
        {
            budgets = budgets.Where(b => b.Status == BudgetStatus.Active);
        }
        else
        {
            // Even when including inactive, always exclude Cancelled budgets
            budgets = budgets.Where(b => b.Status != BudgetStatus.Cancelled);
        }

        // Filter to current period only
        if (request.OnlyCurrentPeriod)
        {
            var today = DateTime.UtcNow;
            budgets = budgets.Where(b => b.ContainsDate(today));
        }

        // Convert to summaries with calculated progress
        var summaries = new List<BudgetSummaryDto>();
        foreach (var budget in budgets.ToList())
        {
            // Load categories if not already loaded
            var loadedBudget = await _budgetRepository.GetBudgetByIdAsync(budget.Id, request.UserId, cancellationToken);
            if (loadedBudget != null)
            {
                var summary = await _calculationService.ToBudgetSummaryAsync(
                    loadedBudget, request.UserId, cancellationToken, request.SpendingCurrency);
                summaries.Add(summary);
            }
        }

        // Sort by start date descending (most recent first), then by name
        IEnumerable<BudgetSummaryDto> ordered = summaries
            .OrderByDescending(b => b.StartDate)
            .ThenBy(b => b.Name);
        if (request.Limit is { } pageLimit)
            ordered = ordered.Skip(request.Offset).Take(pageLimit);
        return ordered;
    }
}
