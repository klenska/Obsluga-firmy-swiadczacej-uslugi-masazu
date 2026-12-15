using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using BackEnd.Models;
using Npgsql;
namespace BackEnd.Endpoints;

public static class ClientsEndpoints
{
    private static readonly Regex EmailRegex = new(
        @"^[^@\s]+@[^@\s]+\.[^@\s]+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PhoneRegex = new(
        @"^\+?[\d\s\-()]{7,30}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static void MapClientsEndpoints(this WebApplication app)
    {
        var connectionString = app.Configuration.GetConnectionString("DefaultConnection");
        var group = app.MapGroup("/api/clients").WithTags("Clients");

        // ZT-12 GET /api/clients - wyszukiwanie klientów po nazwie
        // TODO: dodać wymóg autoryzacji (rola reception)
        group.MapGet("", async ([Required] string? name) =>
        {
            if (string.IsNullOrWhiteSpace(name))
                return Results.BadRequest(new { code = "VALIDATION_ERROR", error = "Podaj nazwę klienta." });

            var trimmedName = name.Trim();
            var escapedName = trimmedName
                .Replace(@"\", @"\\")
                .Replace("%", @"\%")
                .Replace("_", @"\_");

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();

                var sql = @"
                    SELECT id, name, email, phone
                    FROM clients
                    WHERE name ILIKE @pattern ESCAPE '\'
                    ORDER BY name, id";

                await using var cmd = new NpgsqlCommand(sql, connection);
                cmd.Parameters.AddWithValue("pattern", $"%{escapedName}%");

                var list = new List<object>();
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    list.Add(new
                    {
                        id = reader.GetInt32(0),
                        name = reader.GetString(1),
                        email = reader.IsDBNull(2) ? null : reader.GetString(2),
                        phone = reader.IsDBNull(3) ? null : reader.GetString(3)
                    });
                }

                return Results.Ok(list);
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex);
                return Results.Json(
                    new { code = "INTERNAL_ERROR", error = "Wystąpił nieoczekiwany błąd serwera." },
                    statusCode: StatusCodes.Status500InternalServerError
                );
            }
        });

        // ZT-13 POST /api/clients - dodanie klienta do kartoteki
        // TODO: dodać wymóg autoryzacji (rola reception)
        group.MapPost("", async (CreateClientRequest req) =>
        {
            var validationError = ValidateCreateClient(req, out var normalizedName, out var normalizedEmail, out var normalizedPhone);
            if (validationError is not null)
                return Results.BadRequest(new { code = "VALIDATION_ERROR", error = validationError });

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();

                // sprawdzenie duplikatu adresu e-mail (case-insensitive)
                if (normalizedEmail is not null)
                {
                    await using var checkCmd = new NpgsqlCommand("SELECT 1 FROM clients WHERE LOWER(email) = @email", connection);
                    checkCmd.Parameters.AddWithValue("email", normalizedEmail);
                    if (await checkCmd.ExecuteScalarAsync() is not null)
                        return Results.Conflict(new { code = "CLIENT_ALREADY_EXISTS", error = "Klient znajduje się już w kartotece." });
                }

                var insertSql = @"
                    INSERT INTO clients (name, email, phone)
                    VALUES (@name, @email, @phone)
                    RETURNING id";

                int newClientId;
                await using (var cmd = new NpgsqlCommand(insertSql, connection))
                {
                    cmd.Parameters.AddWithValue("name", normalizedName);
                    cmd.Parameters.AddWithValue("email", (object?)normalizedEmail ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("phone", (object?)normalizedPhone ?? DBNull.Value);

                    newClientId = (int)(await cmd.ExecuteScalarAsync())!;
                }

                return Results.Created($"/api/clients/{newClientId}", new
                {
                    id = newClientId,
                    name = normalizedName,
                    email = normalizedEmail,
                    phone = normalizedPhone
                });
            }
            catch (PostgresException ex) when (ex.SqlState == "23505")
            {
                return Results.Conflict(new { code = "CLIENT_ALREADY_EXISTS", error = "Klient znajduje się już w kartotece." });
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex);
                return Results.Json(
                    new { code = "INTERNAL_ERROR", error = "Wystąpił nieoczekiwany błąd serwera." },
                    statusCode: StatusCodes.Status500InternalServerError
                );
            }
        });
    }

    private static string? ValidateCreateClient(
        CreateClientRequest req,
        out string normalizedName,
        out string? normalizedEmail,
        out string? normalizedPhone)
    {
        normalizedName = req.Name?.Trim() ?? string.Empty;
        normalizedEmail = string.IsNullOrWhiteSpace(req.Email) ? null : req.Email.Trim().ToLowerInvariant();
        normalizedPhone = string.IsNullOrWhiteSpace(req.Phone) ? null : req.Phone.Trim();

        if (string.IsNullOrWhiteSpace(normalizedName))
            return "Imię i nazwisko klienta jest wymagane.";

        if (normalizedName.Length > 100)
            return "Imię i nazwisko klienta może mieć maksymalnie 100 znaków.";

        if (normalizedEmail is null && normalizedPhone is null)
            return "Podaj przynajmniej jedną daną kontaktową: adres e-mail lub numer telefonu.";

        if (normalizedEmail is not null)
        {
            if (normalizedEmail.Length > 255 || !EmailRegex.IsMatch(normalizedEmail))
                return "Podany adres e-mail jest nieprawidłowy.";
        }

        if (normalizedPhone is not null)
        {
            var digitCount = normalizedPhone.Count(char.IsDigit);
            if (normalizedPhone.Length > 30 || !PhoneRegex.IsMatch(normalizedPhone) || digitCount < 7 || digitCount > 15)
                return "Podany numer telefonu jest nieprawidłowy.";
        }

        return null;
    }
}