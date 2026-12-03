namespace MyMascada.Application.Features.BankConnections.Services;

/// <summary>
/// Which dates a bank sync fetches. Shared by the sync itself and by transaction imports, which must
/// not add rows the next sync will bring in with the bank's own ID.
/// </summary>
public static class BankSyncWindow
{
    /// <summary>A connection's first sync fetches this many days.</summary>
    public const int FirstSyncDays = 30;

    /// <summary>Later syncs re-fetch this many days before the last sync, to catch delayed transactions.</summary>
    public const int OverlapDays = 3;

    /// <summary>The first UTC date the next sync fetches, given the connection's last successful sync.</summary>
    public static DateTime FetchFrom(DateTime? lastSyncAt, DateTime utcNow) =>
        lastSyncAt?.Date.AddDays(-OverlapDays) ?? utcNow.Date.AddDays(1 - FirstSyncDays);
}
