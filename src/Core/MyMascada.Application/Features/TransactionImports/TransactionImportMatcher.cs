using System.Text.RegularExpressions;

namespace MyMascada.Application.Features.TransactionImports;

/// <summary>
/// Decides which import rows already exist in the account. A row can only match an existing
/// transaction with exactly the same signed amount whose date is within <see cref="DateWindowDays"/>
/// days. Each existing transaction is claimed by at most one row, so a statement with two identical
/// rows against one existing transaction yields one duplicate and one new row. Strong matches
/// (similar description or same reference) are assigned before amount-and-date-only matches, so a
/// weak match never takes a transaction a row matches strongly, and as many rows as possible are
/// matched: strong ones first, then weak ones, moving earlier matches when that lets another row match.
/// </summary>
public static partial class TransactionImportMatcher
{
    public const int DateWindowDays = 3;

    public static IReadOnlyList<ImportRowResult> Match(IReadOnlyList<ImportRow> rows, IReadOnlyList<ImportMatchCandidate> existing)
    {
        var options = rows.Select((row, index) => existing
            .Where(e => e.Amount == row.Amount)
            .Select(e => Describe(row, e))
            .Where(m => m.DayDifference <= DateWindowDays)
            .OrderByDescending(m => m.SameReference)
            .ThenByDescending(m => m.SimilarDescription)
            .ThenBy(m => m.DayDifference)
            .ThenBy(m => m.TransactionId)
            .ToList()).ToList();

        // Maximum matching (augmenting paths), strong edges first, then weak ones among the rows still
        // unmatched. A row keeps its earlier pick unless moving it lets another row match too, so with
        // two identical existing payments both statement rows match even when a greedy pass would
        // give the first row the transaction the second one needs.
        var matches = new ImportRowMatch?[rows.Count];
        var pass = new bool?[rows.Count];
        var owner = new Dictionary<int, int>();
        foreach (var strong in new[] { true, false })
        {
            for (var i = 0; i < rows.Count; i++)
            {
                if (matches[i] is null)
                    TryAssign(i, strong, new HashSet<int>());
            }
        }

        bool TryAssign(int row, bool strong, HashSet<int> visited)
        {
            foreach (var option in options[row])
            {
                if (IsStrong(option) != strong || !visited.Add(option.TransactionId))
                    continue;
                // A taken transaction is freed only if its row can move to another match of its own
                // kind, so weak matching may shift a strong match to another strong candidate but
                // never turns it weak or drops it.
                if (owner.TryGetValue(option.TransactionId, out var holder) &&
                    !TryAssign(holder, pass[holder]!.Value, visited))
                    continue;
                owner[option.TransactionId] = row;
                matches[row] = option;
                pass[row] = strong;
                return true;
            }
            return false;
        }

        return rows.Select((row, i) => new ImportRowResult(i, row,
            matches[i] is null ? ImportRowStatus.New : IsStrong(matches[i]!) ? ImportRowStatus.Duplicate : ImportRowStatus.PossibleDuplicate,
            matches[i])).ToList();
    }

    private static bool IsStrong(ImportRowMatch match) => match.SameReference || match.SimilarDescription;

    private static ImportRowMatch Describe(ImportRow row, ImportMatchCandidate existing)
    {
        var days = Math.Abs(row.Date.DayNumber - DateOnly.FromDateTime(existing.TransactionDate).DayNumber);
        var reference = row.Reference?.Trim();
        var sameReference = !string.IsNullOrEmpty(reference) &&
            (string.Equals(reference, existing.ReferenceNumber?.Trim(), StringComparison.OrdinalIgnoreCase) ||
             string.Equals(reference, existing.ExternalId?.Trim(), StringComparison.OrdinalIgnoreCase));
        return new ImportRowMatch(existing.Id, existing.TransactionDate, existing.Amount, existing.Description, days,
            SimilarDescriptions(row.Description, existing.Description), sameReference);
    }

    /// <summary>
    /// Bank and statement descriptions of the same payment differ in case, punctuation, card and
    /// reference numbers, and trailing location text. Two are similar when their words are equal,
    /// one contains the other, or at least half their distinct words are shared.
    /// </summary>
    public static bool SimilarDescriptions(string a, string b)
    {
        var left = Words(a);
        var right = Words(b);
        if (left.Count == 0 || right.Count == 0)
            return false;
        var joinedLeft = string.Join(' ', left);
        var joinedRight = string.Join(' ', right);
        if (joinedLeft == joinedRight)
            return true;
        if (Math.Min(joinedLeft.Length, joinedRight.Length) >= 4 &&
            (joinedLeft.Contains(joinedRight, StringComparison.Ordinal) || joinedRight.Contains(joinedLeft, StringComparison.Ordinal)))
            return true;
        var shared = left.Intersect(right).Count();
        return shared * 2 >= left.Union(right).Count();
    }

    private static List<string> Words(string text) => NonWord().Replace(text.ToLowerInvariant(), " ")
        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
        // Long digit runs are card, account or reference numbers that vary between sources.
        .Where(word => !(word.Length >= 4 && word.All(char.IsAsciiDigit)))
        .Distinct()
        .ToList();

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex NonWord();
}
