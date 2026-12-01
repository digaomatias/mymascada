using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.IdentityModel.Tokens;

namespace MyMascada.WebAPI.OAuth;

/// <summary>
/// Loads the OpenIddict signing (RSA) and encryption (AES-256) keys from the data directory,
/// creating them on first start. The files are encrypted with Data Protection, whose key ring
/// lives in the same persistent, backed-up volume. Losing them only invalidates issued connector
/// tokens: clients then sign in again.
/// </summary>
internal static class OAuthKeyStore
{
    private const string Purpose = "MyMascada.OAuth.ServerKeys.v1";

    public static (RsaSecurityKey Signing, SymmetricSecurityKey Encryption) LoadOrCreate(
        string directory, IDataProtectionProvider dataProtection)
    {
        Directory.CreateDirectory(directory);
        var protector = dataProtection.CreateProtector(Purpose);

        var rsa = RSA.Create();
        rsa.ImportPkcs8PrivateKey(LoadOrCreate(Path.Combine(directory, "oauth-signing.key"), protector,
            () => { using var key = RSA.Create(2048); return key.ExportPkcs8PrivateKey(); }), out _);

        var aes = LoadOrCreate(Path.Combine(directory, "oauth-encryption.key"), protector,
            () => RandomNumberGenerator.GetBytes(32));

        return (new RsaSecurityKey(rsa) { KeyId = KeyId(rsa.ExportSubjectPublicKeyInfo()) },
            new SymmetricSecurityKey(aes) { KeyId = KeyId(aes) });
    }

    private static byte[] LoadOrCreate(string path, IDataProtector protector, Func<byte[]> create)
    {
        if (File.Exists(path))
        {
            try
            {
                return protector.Unprotect(File.ReadAllBytes(path));
            }
            catch (CryptographicException)
            {
                // The Data Protection ring cannot read this key (e.g. a partial restore). Keep the file
                // for inspection and start over: connected apps are signed out and sign in again.
                var aside = $"{path}.unreadable-{DateTime.UtcNow:yyyyMMddHHmmss}";
                File.Move(path, aside);
                Serilog.Log.Warning("OAuth key {KeyFile} could not be decrypted; moved it to {Aside} and generated a new key. Connected apps must sign in again.",
                    Path.GetFileName(path), Path.GetFileName(aside));
            }
        }

        var key = create();
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temporary, protector.Protect(key));
        try
        {
            // A second API process starting at the same moment keeps whichever file landed first.
            File.Move(temporary, path, overwrite: false);
            return key;
        }
        catch (IOException) when (File.Exists(path))
        {
            File.Delete(temporary);
            return protector.Unprotect(File.ReadAllBytes(path));
        }
    }

    private static string KeyId(byte[] material) =>
        Base64UrlEncoder.Encode(SHA256.HashData(material)[..12]);
}
