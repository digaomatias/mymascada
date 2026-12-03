using MyMascada.Application.Features.TransactionImports;
using Xunit;

namespace MyMascada.Tests.Unit.Features.TransactionImports;

public class TransactionImportMatcherTests
{
    private static readonly DateOnly Day = new(2026, 6, 15);

    private static ImportRow Row(decimal amount, string description, int dayOffset = 0, string? reference = null) =>
        new(Day.AddDays(dayOffset), amount, description, reference);

    private static ImportMatchCandidate Existing(int id, decimal amount, string description, int dayOffset = 0,
        string? referenceNumber = null, string? externalId = null) =>
        new(id, Day.AddDays(dayOffset).ToDateTime(new TimeOnly(11, 0), DateTimeKind.Utc), amount, description, referenceNumber, externalId);

    [Fact]
    public void SameAmountWithinTheWindowAndSimilarDescriptionIsADuplicate()
    {
        var result = TransactionImportMatcher.Match([Row(-45.50m, "COUNTDOWN AUCKLAND 4021 NZ")],
            [Existing(7, -45.50m, "Countdown Auckland", dayOffset: -2)]).Single();

        Assert.Equal(ImportRowStatus.Duplicate, result.Status);
        Assert.Equal(7, result.Match!.TransactionId);
        Assert.Equal(2, result.Match.DayDifference);
        Assert.True(result.Match.SimilarDescription);
        Assert.False(result.Match.SameReference);
    }

    [Fact]
    public void SameAmountAndDateWithAnUnrelatedDescriptionIsOnlyAPossibleDuplicate()
    {
        var result = TransactionImportMatcher.Match([Row(-20m, "Parking")], [Existing(3, -20m, "Coffee club")]).Single();

        Assert.Equal(ImportRowStatus.PossibleDuplicate, result.Status);
        Assert.False(result.Match!.SimilarDescription);
    }

    [Fact]
    public void AMatchingReferenceMakesADuplicateEvenWhenTheDescriptionsDiffer()
    {
        var result = TransactionImportMatcher.Match([Row(500m, "Payment received", reference: "AB123")],
            [Existing(9, 500m, "AMEX CREDIT", dayOffset: 1, externalId: "ab123")]).Single();

        Assert.Equal(ImportRowStatus.Duplicate, result.Status);
        Assert.True(result.Match!.SameReference);
    }

    [Theory]
    [InlineData(-45.51, 0)]   // a different amount, even by a cent
    [InlineData(45.50, 0)]    // the opposite sign
    [InlineData(-45.50, 4)]   // outside the three-day window
    public void RowsOutsideTheAmountOrDateRulesAreNew(decimal amount, int dayOffset)
    {
        var result = TransactionImportMatcher.Match([Row(amount, "Countdown", dayOffset)], [Existing(1, -45.50m, "Countdown")]).Single();

        Assert.Equal(ImportRowStatus.New, result.Status);
        Assert.Null(result.Match);
    }

    [Fact]
    public void EachExistingTransactionIsClaimedByOnlyOneRow()
    {
        // Two identical coffees on the statement, one already in the account: one of them is new.
        var results = TransactionImportMatcher.Match([Row(-5m, "Coffee"), Row(-5m, "Coffee")], [Existing(4, -5m, "Coffee")]);

        Assert.Equal([ImportRowStatus.Duplicate, ImportRowStatus.New], results.Select(r => r.Status));
    }

    [Fact]
    public void AWeakMatchDoesNotTakeTheTransactionALaterRowMatchesStrongly()
    {
        var results = TransactionImportMatcher.Match([Row(-30m, "Unrelated shop"), Row(-30m, "Petrol station")],
            [Existing(5, -30m, "PETROL STATION 1234")]);

        Assert.Equal(ImportRowStatus.New, results[0].Status);
        Assert.Equal(ImportRowStatus.Duplicate, results[1].Status);
        Assert.Equal(5, results[1].Match!.TransactionId);
    }

    [Fact]
    public void RepeatedPaymentsAreMatchedAsFullyAsTheWindowAllows()
    {
        // Coffees recorded on the 10th and 12th; the statement lists the 10th first, then the 7th.
        // A greedy pass gives the 10th to the first row and leaves the 7th unmatched.
        var results = TransactionImportMatcher.Match([Row(-5m, "Coffee", dayOffset: 10), Row(-5m, "Coffee", dayOffset: 7)],
            [Existing(1, -5m, "Coffee", dayOffset: 10), Existing(2, -5m, "Coffee", dayOffset: 12)]);

        Assert.All(results, r => Assert.Equal(ImportRowStatus.Duplicate, r.Status));
        Assert.Equal([2, 1], results.Select(r => r.Match!.TransactionId));
    }

    [Fact]
    public void AStrongMatchMovesToAnotherStrongCandidateSoAWeakRowCanMatch()
    {
        // Coffee could take either coffee; taking the 17th leaves the 15th for the parking row.
        var results = TransactionImportMatcher.Match([Row(-5m, "Coffee", dayOffset: 0), Row(-5m, "Parking", dayOffset: -3)],
            [Existing(1, -5m, "Coffee", dayOffset: 0), Existing(2, -5m, "Coffee", dayOffset: 2)]);

        Assert.Equal(ImportRowStatus.Duplicate, results[0].Status);
        Assert.Equal(2, results[0].Match!.TransactionId);
        Assert.Equal(ImportRowStatus.PossibleDuplicate, results[1].Status);
        Assert.Equal(1, results[1].Match!.TransactionId);
    }

    [Fact]
    public void AWeakMatchNeverDisplacesAStrongOne()
    {
        var results = TransactionImportMatcher.Match([Row(-8m, "Cinema"), Row(-8m, "Unrelated")],
            [Existing(1, -8m, "Cinema")]);

        Assert.Equal(ImportRowStatus.Duplicate, results[0].Status);
        Assert.Equal(ImportRowStatus.New, results[1].Status);
    }

    [Fact]
    public void TheClosestStrongMatchIsPreferred()
    {
        var result = TransactionImportMatcher.Match([Row(-12m, "Bakery")],
            [Existing(1, -12m, "Bakery", dayOffset: -3), Existing(2, -12m, "Bakery", dayOffset: 1)]).Single();

        Assert.Equal(2, result.Match!.TransactionId);
    }

    [Theory]
    [InlineData("POS W/D COUNTDOWN-12:30", "Countdown", true)]
    [InlineData("Netflix.com 8829301", "NETFLIX.COM", true)]
    [InlineData("Spotify", "Netflix", false)]
    [InlineData("1234 5678", "Anything", false)]
    public void DescriptionsAreComparedByWords(string left, string right, bool similar) =>
        Assert.Equal(similar, TransactionImportMatcher.SimilarDescriptions(left, right));
}
