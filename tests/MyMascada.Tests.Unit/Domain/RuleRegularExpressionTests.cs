using System.Text.RegularExpressions;
using FluentAssertions;
using MyMascada.Domain.Common;
using Xunit;

namespace MyMascada.Tests.Unit.Domain;

public sealed class RuleRegularExpressionTests
{
    [Theory]
    [InlineData("COUNTDOWN AUCKLAND", "^count(down)?", RegexOptions.IgnoreCase, true)]
    [InlineData("PAK N SAVE", "^countdown", RegexOptions.IgnoreCase, false)]
    [InlineData("Countdown", "^countdown$", RegexOptions.None, false)]
    public void MatchesOrdinaryPatterns(string input, string pattern, RegexOptions options, bool expected)
    {
        RuleRegularExpression.IsMatch(input, pattern, options).Should().Be(expected);
    }

    [Fact]
    public void KeepsSupportingExistingBacktrackingOnlyPatterns()
    {
        // Backreferences and lookarounds are not supported by NonBacktracking; older rules may use them.
        RuleRegularExpression.IsMatch("ABAB PAYMENT", @"^(AB)\1", RegexOptions.None).Should().BeTrue();
        RuleRegularExpression.IsMatch("UBER EATS", @"^UBER(?! TRIP)", RegexOptions.None).Should().BeTrue();
        RuleRegularExpression.IsMatch("UBER TRIP", @"^UBER(?! TRIP)", RegexOptions.None).Should().BeFalse();
    }

    [Fact]
    public void OptionsIncompatibleWithTheLinearEngineUseTheTimedFallback()
    {
        RuleRegularExpression.IsMatch("UBER EATS", "EATS", RegexOptions.RightToLeft).Should().BeTrue();
        RuleRegularExpression.IsMatch("UBER EATS", "^uber", RegexOptions.ECMAScript | RegexOptions.IgnoreCase).Should().BeTrue();
    }

    [Fact]
    public void InvalidPatternsNeverMatch()
    {
        RuleRegularExpression.IsMatch("anything", "(unclosed", RegexOptions.None).Should().BeFalse();
    }

    [Fact]
    public void CatastrophicPatternsFinishQuicklyOnTheLinearEngine()
    {
        var input = new string('a', 5_000) + "!";
        var started = DateTime.UtcNow;

        RuleRegularExpression.IsMatch(input, "^(a+)+$", RegexOptions.None).Should().BeFalse();

        (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(1));
    }
}
