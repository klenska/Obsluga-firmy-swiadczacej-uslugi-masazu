using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;
namespace BackEnd.Auth;

public class JwtTokenService
{
    private readonly string _secret;
    private readonly string _issuer;
    private readonly string _audience;
    private readonly int _expiresInSeconds;

    public JwtTokenService(IConfiguration configuration)
    {
        var jwtSection = configuration.GetSection("Jwt");
        _secret = jwtSection["Secret"] ?? throw new InvalidOperationException("Brak konfiguracji Jwt:Secret.");
        _issuer = jwtSection["Issuer"] ?? "MasuMasuSPA";
        _audience = jwtSection["Audience"] ?? "MasuMasuSPA.Api";
        _expiresInSeconds = int.TryParse(jwtSection["ExpiresInSeconds"], out var seconds) && seconds > 0
            ? seconds
            : 3600;
    }

    public (string AccessToken, int ExpiresIn) CreateUserToken(int userId, string email, string role, int? clientId)
    {
        // Dla roli client w polu 'sub' zapisujemy client_id (zgodnie z sekcją 7 dokumentacji: client_id = @sub)
        var subject = role == "client" && clientId.HasValue
            ? clientId.Value.ToString()
            : userId.ToString();

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, subject),
            new(JwtRegisteredClaimNames.Email, email),
            new("role", role),
            new("userId", userId.ToString())
        };

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_secret));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            issuer: _issuer,
            audience: _audience,
            claims: claims,
            expires: DateTime.UtcNow.AddSeconds(_expiresInSeconds),
            signingCredentials: credentials
        );

        var tokenString = new JwtSecurityTokenHandler().WriteToken(token);
        return (tokenString, _expiresInSeconds);
    }
}