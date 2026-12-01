using System.Security.Cryptography;
using System.Text;

namespace MyMascada.Application.Common.Security;

/// <summary>
/// A non-reversible fingerprint of a user's security stamp. The stamp changes on password change
/// and reset, so comparing fingerprints tells whether a token or grant predates that change
/// without exposing the stamp itself.
/// </summary>
public static class CredentialVersion
{
    /// <summary>Claim carrying the fingerprint in web access tokens and connector grants.</summary>
    public const string ClaimType = "mm_cv";

    public static string Of(string securityStamp) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("mymascada-credential-version:" + securityStamp)))[..32];
}
