using BackEnd.Models;
using Npgsql;
using System.Globalization;
namespace BackEnd.Endpoints;


public static class RoomsEndpoints
{
    public static void MapRoomsEndpoints(this WebApplication app)
    {
        var connectionString = app.Configuration.GetConnectionString("DefaultConnection");
        var group = app.MapGroup("/api/rooms").WithTags("Rooms");

        // ZP-03 GET /api/rooms - endpoint do pobierania listy gabinetów
        group.MapGet("", async () =>
        {
            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();

                // zapytanie sql
                var sql = @"
                    SELECT id, name, description
                    FROM rooms
                    ORDER BY id";

                await using var command = new NpgsqlCommand(sql, connection);
                await using var reader = await command.ExecuteReaderAsync();

                var roomsList = new List<object>();

                // czytanie wyników
                while (await reader.ReadAsync())
                {
                    roomsList.Add(new
                    {
                        id = reader.GetInt32(0),
                        name = reader.GetString(1),
                        description = reader.IsDBNull(2) ? "" : reader.GetString(2)
                    });
                }

                return Results.Ok(roomsList);
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex);
                return Results.Json(
                    new { code = "INTERNAL_ERROR", error = "Wystąpił nieoczekiwany błąd serwera." },
                    statusCode: StatusCodes.Status500InternalServerError
                );
            }
        }).RequireRateLimiting("public-get");

        // ZT-10 POST /api/rooms/{id}/closures - endpoint do zablokowania gabinetu
        // TODO: dodać wymóg autoryzacji (rola reception) po wdrożeniu JWT
        group.MapPost("/{id:int}/closures", async (int id, RoomClosureRequest req) =>
        {
            var validationError = ValidateDate(req.Date, disallowPast: true, out var closedDate);
            if (validationError is not null)
                return Results.BadRequest(new { code = "VALIDATION_ERROR", error = validationError });

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();

                // sprawdzenie, czy w podanym dniu istnieją aktywne rezerwacje w tym gabinecie
                var activeReservationSql = @"
                    SELECT 1
                    FROM reservations
                    WHERE room_id = @roomId
                    AND reservation_date = @closedDate
                    AND status = 'confirmed'
                    LIMIT 1";

                await using (var checkCmd = new NpgsqlCommand(activeReservationSql, connection))
                {
                    checkCmd.Parameters.AddWithValue("roomId", id);
                    checkCmd.Parameters.AddWithValue("closedDate", closedDate);

                    if (await checkCmd.ExecuteScalarAsync() is not null)
                        return Results.Conflict(new { code = "CLOSURE_CONFLICT", error = $"Nie można zablokować gabinetu o ID {id} w dniu {closedDate:yyyy-MM-dd}, ponieważ istnieją aktywne rezerwacje." });
                }

                // zapytanie sql
                var sql = @"
                    INSERT INTO rooms_closures (room_id, closed_date)
                    VALUES (@roomId, @closedDate)";

                await using var command = new NpgsqlCommand(sql, connection);
                command.Parameters.AddWithValue("roomId", id);
                command.Parameters.AddWithValue("closedDate", closedDate);

                await command.ExecuteNonQueryAsync();

                var formattedDate = closedDate.ToString("yyyy-MM-dd");
                return Results.Created(
                    $"/api/rooms/{id}/closures/{formattedDate}",
                    new { roomId = id, date = formattedDate }
                );
            }
            catch (PostgresException ex) when (ex.SqlState == "23503")
            {
                return Results.NotFound(new { code = "ROOM_NOT_FOUND", error = $"Gabinet o ID {id} nie istnieje." });
            }
            catch (PostgresException ex) when (ex.SqlState == "23505")
            {
                return Results.Conflict(new { code = "CLOSURE_CONFLICT", error = $"Gabinet o ID {id} jest już zablokowany w dniu {closedDate:yyyy-MM-dd}." });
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

        // ZT-11 DELETE /api/rooms/{id}/closures/{date} - endpoint do odblokowania gabinetu
        // TODO: dodać wymóg autoryzacji (rola reception) po wdrożeniu JWT

        group.MapDelete("/{id:int}/closures/{date}", async (int id, string date) =>
        {
            var validationError = ValidateDate(date, disallowPast: false, out var closedDate);
            if (validationError is not null)
                return Results.BadRequest(new { code = "VALIDATION_ERROR", error = validationError });

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();

                // zapytanie sql
                var deleteSql = @"
                    DELETE FROM rooms_closures
                    WHERE room_id = @roomId AND closed_date = @closedDate";

                await using (var command = new NpgsqlCommand(deleteSql, connection))
                {
                    command.Parameters.AddWithValue("roomId", id);
                    command.Parameters.AddWithValue("closedDate", closedDate);

                    var rowsAffected = await command.ExecuteNonQueryAsync();
                    if (rowsAffected == 0)
                    {
                        // sprawdzenie, czy gabinet w ogóle istnieje, żeby rozróżnić 404 ROOM_NOT_FOUND od CLOSURE_NOT_FOUND
                        await using var checkCmd = new NpgsqlCommand("SELECT 1 FROM rooms WHERE id = @roomId", connection);
                        checkCmd.Parameters.AddWithValue("roomId", id);

                        var roomExists = await checkCmd.ExecuteScalarAsync() is not null;
                        if (!roomExists)
                            return Results.NotFound(new { code = "ROOM_NOT_FOUND", error = $"Gabinet o ID {id} nie istnieje." });

                        return Results.NotFound(new { code = "CLOSURE_NOT_FOUND", error = $"Brak blokady dla gabinetu o ID {id} w dniu {closedDate:yyyy-MM-dd}." });
                    }
                }

                return Results.NoContent();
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

    // pomocnicza funkcja walidująca datę
    private static string? ValidateDate(string? dateStr, bool disallowPast, out DateOnly parsedDate)
    {
        parsedDate = default;

        if (string.IsNullOrWhiteSpace(dateStr))
            return "Data jest wymagana.";

        if (!DateOnly.TryParseExact(dateStr, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsedDate))
            return "Data musi mieć format RRRR-MM-DD.";

        if (disallowPast && parsedDate < DateOnly.FromDateTime(DateTime.Today))
            return "Data blokady nie może być z przeszłości.";

        return null;
    }
}