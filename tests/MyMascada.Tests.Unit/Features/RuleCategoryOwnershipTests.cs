using FluentAssertions;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.Rules.Commands;
using MyMascada.Application.Features.Rules.Handlers;
using MyMascada.Domain.Entities;
using NSubstitute;
using Xunit;

namespace MyMascada.Tests.Unit.Features;

/// <summary>
/// Rules may only target the user's own or system categories, so a rule can never
/// reference (and later display) another user's private category.
/// </summary>
public sealed class RuleCategoryOwnershipTests
{
    private readonly Guid _userId = Guid.NewGuid();
    private readonly ICategorizationRuleRepository _rules = Substitute.For<ICategorizationRuleRepository>();
    private readonly ICategoryRepository _categories = Substitute.For<ICategoryRepository>();

    [Fact]
    public async Task CreatingARuleForAnotherUsersCategoryIsRejected()
    {
        _categories.ExistsAsync(99, _userId).Returns(false);
        var handler = new CreateRuleCommandHandler(_rules, _categories);

        var act = () => handler.Handle(new CreateRuleCommand
        {
            UserId = _userId, Name = "Groceries", CategoryId = 99, Pattern = "COUNTDOWN"
        }, CancellationToken.None);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("CategoryId");
        await _rules.DidNotReceiveWithAnyArgs().CreateRuleAsync(default!, default);
    }

    [Fact]
    public async Task RetargetingARuleToAnotherUsersCategoryIsRejected()
    {
        _categories.ExistsAsync(99, _userId).Returns(false);
        _rules.GetRuleByIdAsync(5, _userId, Arg.Any<CancellationToken>()).Returns(new CategorizationRule
        {
            Id = 5, UserId = _userId, Name = "Groceries", CategoryId = 3, Pattern = "COUNTDOWN"
        });
        var unitOfWork = Substitute.For<IUnitOfWork>();
        var handler = new UpdateRuleCommandHandler(_rules, unitOfWork, _categories);

        var act = () => handler.Handle(new UpdateRuleCommand
        {
            RuleId = 5, UserId = _userId, Name = "Groceries", CategoryId = 99, Pattern = "COUNTDOWN"
        }, CancellationToken.None);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("CategoryId");
        await _rules.DidNotReceiveWithAnyArgs().UpdateRuleAsync(default!, default);
    }

    [Fact]
    public async Task UpdatingAMissingRuleReportsNotFoundEvenWithAnUnavailableCategory()
    {
        _categories.ExistsAsync(Arg.Any<int>(), _userId).Returns(false);
        _rules.GetRuleByIdAsync(5, _userId, Arg.Any<CancellationToken>()).Returns((CategorizationRule?)null);
        var handler = new UpdateRuleCommandHandler(_rules, Substitute.For<IUnitOfWork>(), _categories);

        var act = () => handler.Handle(new UpdateRuleCommand
        {
            RuleId = 5, UserId = _userId, Name = "Groceries", CategoryId = 3, Pattern = "COUNTDOWN"
        }, CancellationToken.None);

        await act.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task CreatingARuleFromASuggestionForAnotherUsersCategoryIsRejected()
    {
        _categories.ExistsAsync(99, _userId).Returns(false);
        var handler = new CreateRuleFromSuggestionCommandHandler(_rules, _categories);

        var act = () => handler.Handle(new CreateRuleFromSuggestionCommand
        {
            UserId = _userId, Name = "Groceries", CategoryId = 99, Pattern = "COUNTDOWN", Type = "Contains"
        }, CancellationToken.None);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("CategoryId");
        await _rules.DidNotReceiveWithAnyArgs().CreateRuleAsync(default!, default);
    }
}
