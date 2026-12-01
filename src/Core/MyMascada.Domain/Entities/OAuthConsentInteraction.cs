namespace MyMascada.Domain.Entities;

/// <summary>
/// One pending "connect an app" request (e.g. Claude asking for access through OAuth).
/// Created when the authorization request arrives, decided by the signed-in user on the
/// consent page, and consumed exactly once when the browser that started it comes back.
/// Only hashes of the handle and browser-binding secret are stored.
/// </summary>
public class OAuthConsentInteraction
{
    public Guid Id { get; set; }

    /// <summary>SHA-256 (hex) of the opaque handle shown in the consent URL.</summary>
    public string HandleHash { get; set; } = string.Empty;

    /// <summary>SHA-256 (hex) of the secret in the browser-binding cookie.</summary>
    public string BindingHash { get; set; } = string.Empty;

    public string ClientId { get; set; } = string.Empty;

    /// <summary>The original authorization request query string, which the continuation must repeat exactly.</summary>
    public string RequestQuery { get; set; } = string.Empty;

    /// <summary>Space-separated scopes the client asked for.</summary>
    public string RequestedScopes { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }

    public Guid? UserId { get; set; }
    public bool? Approved { get; set; }

    /// <summary>Space-separated scopes the user granted.</summary>
    public string? GrantedScopes { get; set; }

    /// <summary>Hash of the user's security stamp when they decided; a password change in between voids the grant.</summary>
    public string? CredentialVersion { get; set; }

    public DateTime? DecidedAt { get; set; }
    public DateTime? ConsumedAt { get; set; }

    /// <summary>Optimistic concurrency token so a decision or consume can only win once.</summary>
    public Guid Version { get; set; } = Guid.NewGuid();
}
