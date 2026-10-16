using System.Security.Cryptography;
using System.Text;
using GooberBox.Api.Models;

namespace GooberBox.Api.Services;

// Stateless password-reset tokens — no DB table. A token is `userId.expiryUnix.signature`, where the
// signature is an HMAC over "userId.expiryUnix" keyed by the JWT secret PLUS the user's CURRENT password
// hash. Binding to the hash makes a token single-use automatically: the moment the password changes the
// hash changes, so any outstanding token stops validating. Tokens also carry a 10-minute expiry.
public class PasswordResetService(IConfiguration config)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public string Issue(User user)
    {
        var exp = DateTimeOffset.UtcNow.Add(Lifetime).ToUnixTimeSeconds();
        var payload = $"{user.UserId}.{exp}";
        return $"{payload}.{Sign(payload, user.PasswordHash)}";
    }

    // Splits a token into its parts without trusting them yet. Returns null if malformed.
    public (int userId, long exp, string sig)? Read(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var parts = token.Split('.');
        if (parts.Length != 3) return null;
        if (!int.TryParse(parts[0], out var userId)) return null;
        if (!long.TryParse(parts[1], out var exp)) return null;
        return (userId, exp, parts[2]);
    }

    public bool IsExpired(long expUnix) => DateTimeOffset.UtcNow.ToUnixTimeSeconds() > expUnix;

    // Recomputes the signature with the user's current hash and compares in constant time.
    public bool Verify(int userId, long exp, string sig, string passwordHash)
    {
        var expected = Sign($"{userId}.{exp}", passwordHash);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(sig));
    }

    private string Sign(string payload, string passwordHash)
    {
        var secret = config["Jwt:Secret"] ?? throw new InvalidOperationException("Jwt:Secret is not configured");
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret + "|pwreset"));
        var mac = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload + "|" + passwordHash));
        return Base64UrlEncode(mac);
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
