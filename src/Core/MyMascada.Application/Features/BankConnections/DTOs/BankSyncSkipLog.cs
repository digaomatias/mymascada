using System.Text.Json;

namespace MyMascada.Application.Features.BankConnections.DTOs;

/// <summary>
/// A bank transaction a sync did not import because it matched one already in the account.
/// </summary>
/// <param name="Date">The date the provider reported.</param>
/// <param name="Amount">The signed amount the provider reported.</param>
/// <param name="Description">The provider's description, shortened to <see cref="BankSyncSkipLog.MaxDescriptionLength"/>.</param>
/// <param name="MatchedTransactionId">The existing transaction it matched, when the analysis named one.</param>
/// <param name="Reason">
/// <c>sameProviderId</c> when the existing transaction carries the same provider transaction ID,
/// <c>likelyDuplicate</c> when it matched on amount, date and description.
/// </param>
/// <param name="Confidence">The match confidence, from 0 to 1.</param>
public sealed record SkippedBankTransaction(
    DateTime Date, decimal Amount, string Description, int? MatchedTransactionId, string Reason, decimal Confidence);

/// <summary>
/// What a sync skipped, stored as the sync log's <c>Details</c> JSON. Holds at most
/// <see cref="MaxEntries"/> rows; the log's skip count stays the full total.
/// </summary>
public sealed record BankSyncSkipLog(IReadOnlyList<SkippedBankTransaction> Skipped)
{
    public const int MaxEntries = 100;
    public const int MaxDescriptionLength = 200;

    public const string SameProviderId = "sameProviderId";
    public const string LikelyDuplicate = "likelyDuplicate";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string Serialize() => JsonSerializer.Serialize(this, Json);

    /// <summary>The skip log stored in a sync log's details, or null for logs written before it was recorded.</summary>
    public static BankSyncSkipLog? TryParse(string? details)
    {
        if (string.IsNullOrWhiteSpace(details))
            return null;
        try
        {
            var log = JsonSerializer.Deserialize<BankSyncSkipLog>(details, Json);
            return log?.Skipped is null ? null : log;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string Shorten(string description) =>
        description.Length <= MaxDescriptionLength ? description : description[..MaxDescriptionLength];
}

/// <summary>The outcome of one connection within a sync job.</summary>
public sealed record BankSyncConnectionResultDto(
    int ConnectionId, int? SyncLogId, bool Succeeded, int TransactionsImported, int TransactionsSkipped);
