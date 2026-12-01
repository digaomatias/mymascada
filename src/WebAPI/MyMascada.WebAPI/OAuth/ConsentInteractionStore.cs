using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using MyMascada.Domain.Entities;
using MyMascada.Infrastructure.Data;

namespace MyMascada.WebAPI.OAuth;

/// <summary>
/// Persists pending "connect an app" consent requests. A decision and the final consume each
/// succeed at most once (optimistic concurrency on <see cref="OAuthConsentInteraction.Version"/>).
/// </summary>
public sealed class ConsentInteractionStore
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    /// <summary>Open (undecided, unexpired) consent requests one client may have at a time.</summary>
    public const int MaxLivePerClient = 20;

    private readonly ApplicationDbContext _db;

    public ConsentInteractionStore(ApplicationDbContext db) => _db = db;

    public async Task<(string Handle, string BindingSecret, DateTime ExpiresAt)> CreateAsync(
        string clientId, string requestQuery, IEnumerable<string> requestedScopes, CancellationToken ct)
    {
        var handle = NewSecret();
        var binding = NewSecret();
        var now = DateTime.UtcNow;
        _db.OAuthConsentInteractions.Add(new OAuthConsentInteraction
        {
            Id = Guid.NewGuid(),
            HandleHash = Hash(handle),
            BindingHash = Hash(binding),
            ClientId = clientId,
            RequestQuery = requestQuery,
            RequestedScopes = string.Join(' ', requestedScopes),
            CreatedAt = now,
            ExpiresAt = now + Lifetime
        });
        await _db.SaveChangesAsync(ct);
        return (handle, binding, now + Lifetime);
    }

    public Task<int> CountLiveAsync(string clientId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        return _db.OAuthConsentInteractions.CountAsync(
            i => i.ClientId == clientId && i.ConsumedAt == null && i.ExpiresAt > now, ct);
    }

    /// <summary>Finds a live (unexpired, unconsumed) interaction by its handle.</summary>
    public async Task<OAuthConsentInteraction?> FindLiveAsync(string? handle, CancellationToken ct)
    {
        if (!IsWellFormed(handle))
            return null;

        var hash = Hash(handle!);
        var now = DateTime.UtcNow;
        return await _db.OAuthConsentInteractions
            .FirstOrDefaultAsync(i => i.HandleHash == hash && i.ConsumedAt == null && i.ExpiresAt > now, ct);
    }

    /// <summary>Records the user's decision. False when it was already decided (or raced).</summary>
    public async Task<bool> DecideAsync(OAuthConsentInteraction interaction, Guid userId, bool approved,
        IEnumerable<string> grantedScopes, string credentialVersion, CancellationToken ct)
    {
        if (interaction.DecidedAt is not null)
            return false;

        interaction.UserId = userId;
        interaction.Approved = approved;
        interaction.GrantedScopes = approved ? string.Join(' ', grantedScopes) : string.Empty;
        interaction.CredentialVersion = credentialVersion;
        interaction.DecidedAt = DateTime.UtcNow;
        return await TrySaveAsync(interaction, ct);
    }

    /// <summary>Marks the interaction used. False when another request consumed it first.</summary>
    public async Task<bool> ConsumeAsync(OAuthConsentInteraction interaction, CancellationToken ct)
    {
        interaction.ConsumedAt = DateTime.UtcNow;
        return await TrySaveAsync(interaction, ct);
    }

    public static bool BindingMatches(OAuthConsentInteraction interaction, string? bindingSecret) =>
        IsWellFormed(bindingSecret) &&
        CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(Hash(bindingSecret!)), Encoding.ASCII.GetBytes(interaction.BindingHash));

    /// <summary>
    /// The cookie binding a consent request to the browser that started it. A short, non-secret
    /// suffix keeps concurrent sign-ins in one browser apart.
    /// </summary>
    public static string BindingCookieName(string handle) => "mm_oauth_" + Hash(handle)[..12];

    /// <summary>True when this request carries the binding cookie of the browser that started the interaction.</summary>
    public static bool IsFromStartingBrowser(OAuthConsentInteraction interaction, string handle, IRequestCookieCollection cookies) =>
        BindingMatches(interaction, cookies[BindingCookieName(handle)]);

    public static bool IsWellFormed(string? secret) =>
        secret is { Length: 43 } && secret.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private async Task<bool> TrySaveAsync(OAuthConsentInteraction interaction, CancellationToken ct)
    {
        interaction.Version = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(interaction).State = EntityState.Detached;
            return false;
        }
    }

    private static string NewSecret() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
