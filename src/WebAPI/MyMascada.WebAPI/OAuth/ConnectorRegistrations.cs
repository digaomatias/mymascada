using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MyMascada.Infrastructure.Data;
using OpenIddict.EntityFrameworkCore.Models;

namespace MyMascada.WebAPI.OAuth;

/// <summary>
/// Housekeeping for self-registered (dynamic registration) connector clients. A client counts as
/// unused until it holds a grant or token.
/// </summary>
public static class ConnectorRegistrations
{
    /// <summary>Registered-at time stored in each self-registered client's properties.</summary>
    public const string RegisteredAtProperty = "mm_registered_at";

    public const int MaxUnused = 500;

    /// <summary>
    /// Makes room for a new registration. When the unused-client cap is reached, the oldest unused
    /// clients older than <paramref name="minimumAge"/> are removed instead of refusing everyone, so
    /// anonymous registrations cannot lock out real users for long. False only when nothing old
    /// enough can be removed.
    /// </summary>
    public static async Task<bool> EnsureCapacityAsync(ApplicationDbContext db, TimeSpan minimumAge, CancellationToken ct)
    {
        var unused = Unused(db);
        var count = await unused.CountAsync(ct);
        if (count < MaxUnused)
            return true;

        // At most MaxUnused (+ a few) rows: the registration time is in the JSON properties.
        var cutoff = DateTimeOffset.UtcNow - minimumAge;
        var evictable = (await unused.Select(a => new { a.Id, a.Properties }).ToListAsync(ct))
            .Select(a => (a.Id, RegisteredAt: RegisteredAt(a.Properties)))
            .Where(a => a.RegisteredAt is { } at && at < cutoff)
            .OrderBy(a => a.RegisteredAt)
            .Take(count - MaxUnused + 1)
            .Select(a => a.Id)
            .ToList();
        if (evictable.Count == 0)
            return false;

        await DeleteUnusedAsync(db, evictable, ct);
        return true;
    }

    /// <summary>Deletes unused self-registered clients registered before <paramref name="cutoff"/>.</summary>
    public static async Task<int> DeleteUnusedOlderThanAsync(ApplicationDbContext db, DateTimeOffset cutoff, CancellationToken ct)
    {
        var stale = (await Unused(db).Select(a => new { a.Id, a.Properties }).ToListAsync(ct))
            .Where(a => RegisteredAt(a.Properties) is { } at && at < cutoff)
            .Select(a => a.Id)
            .ToList();
        return stale.Count == 0 ? 0 : await DeleteUnusedAsync(db, stale, ct);
    }

    // A client is in use once it holds a grant or token, or while a user is still on its consent page.
    private static IQueryable<OpenIddictEntityFrameworkCoreApplication<Guid>> Unused(ApplicationDbContext db)
    {
        var now = DateTime.UtcNow;
        return db.Set<OpenIddictEntityFrameworkCoreApplication<Guid>>()
            .Where(a => !a.Authorizations.Any() && !a.Tokens.Any() && a.Properties != null &&
                        !db.OAuthConsentInteractions.Any(i => i.ClientId == a.ClientId && i.ExpiresAt > now));
    }

    // Re-checks "unused" in the delete itself, so a client that just got a grant is never removed.
    private static Task<int> DeleteUnusedAsync(ApplicationDbContext db, List<Guid> ids, CancellationToken ct) =>
        Unused(db).Where(a => ids.Contains(a.Id)).ExecuteDeleteAsync(ct);

    private static DateTimeOffset? RegisteredAt(string? properties)
    {
        if (properties is null)
            return null;
        try
        {
            using var document = JsonDocument.Parse(properties);
            return document.RootElement.TryGetProperty(RegisteredAtProperty, out var value) &&
                   value.TryGetDateTimeOffset(out var registeredAt)
                ? registeredAt
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
