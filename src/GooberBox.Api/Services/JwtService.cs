using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace GooberBox.Api.Services;

// Issues standard HS256 JWTs. The same secret is shared with the legacy PHP "auth bridge" shim,
// which verifies these tokens so un-migrated PHP pages recognize the logged-in user.
public class JwtService(IConfiguration cfg)
{
    public (string token, DateTime expiresUtc) Issue(string username, string role)
    {
        var secret = cfg["Jwt:Secret"] ?? throw new InvalidOperationException("Jwt:Secret not configured");
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var expires = DateTime.UtcNow.AddMinutes(int.Parse(cfg["Jwt:ExpiryMinutes"] ?? "720"));

        var token = new JwtSecurityToken(
            issuer: cfg["Jwt:Issuer"],
            claims: new[]
            {
                new Claim(JwtRegisteredClaimNames.Sub, username),
                new Claim("role", role),
            },
            expires: expires,
            signingCredentials: creds);

        return (new JwtSecurityTokenHandler().WriteToken(token), expires);
    }
}
