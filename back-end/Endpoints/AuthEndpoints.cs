using BackEnd.Auth;
using BackEnd.Models;
using Npgsql;
namespace BackEnd.Endpoints;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this WebApplication app)
    {
        var connectionString = app.Configuration.GetConnectionString("DefaultConnection");
        var group = app.MapGroup("/api/auth").WithTags("Auth");

        // ZP-05 POST /api/auth/register - rejestracja konta klienta
        // TODO: uzupełnić po decyzji zespołu w sprawie pól name/phone i łączenia z kartoteką (ZT-13)
        group.MapPost("/register", () => Results.StatusCode(StatusCodes.Status501NotImplemented))
            .RequireRateLimiting("auth-login");

        // ZP-06 POST /api/auth/login - logowanie użytkownika i wydanie tokenu JWT
        group.MapPost("/login", async (LoginRequest req, JwtTokenService tokenService) =>
        {
            var email = req.Email?.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(req.Password))
                return Results.BadRequest(new { code = "VALIDATION_ERROR", error = "Adres e-mail i hasło są wymagane." });

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();

                var sql = @"
                    SELECT id, email, password_hash, role, client_id
                    FROM users
                    WHERE LOWER(email) = @email";

                int userId;
                string dbEmail, passwordHash, role;
                int? clientId;

                await using (var cmd = new NpgsqlCommand(sql, connection))
                {
                    cmd.Parameters.AddWithValue("email", email);
                    await using var reader = await cmd.ExecuteReaderAsync();

                    if (!await reader.ReadAsync())
                    {
                        return Results.Json(
                            new { code = "INVALID_CREDENTIALS", error = "Nieprawidłowy adres e-mail lub hasło." },
                            statusCode: StatusCodes.Status401Unauthorized
                        );
                    }

                    userId = reader.GetInt32(0);
                    dbEmail = reader.GetString(1);
                    passwordHash = reader.GetString(2);
                    role = reader.GetString(3);
                    clientId = reader.IsDBNull(4) ? null : reader.GetInt32(4);
                }

                if (!PasswordHasher.Verify(req.Password, passwordHash))
                {
                    return Results.Json(
                        new { code = "INVALID_CREDENTIALS", error = "Nieprawidłowy adres e-mail lub hasło." },
                        statusCode: StatusCodes.Status401Unauthorized
                    );
                }

                var (accessToken, expiresIn) = tokenService.CreateUserToken(userId, dbEmail, role, clientId);

                return Results.Ok(new
                {
                    accessToken,
                    tokenType = "Bearer",
                    expiresIn
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex);
                return Results.Json(
                    new { code = "INTERNAL_ERROR", error = "Wystąpił nieoczekiwany błąd serwera." },
                    statusCode: StatusCodes.Status500InternalServerError
                );
            }
        }).RequireRateLimiting("auth-login");
    }
}