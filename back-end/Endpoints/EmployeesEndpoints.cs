using System.Globalization;
using BackEnd.Models;
using Npgsql;
namespace BackEnd.Endpoints;

public static class EmployeesEndpoints{
    public static void MapEmployeesEndpoints(this WebApplication app){
        var connectionString = app.Configuration.GetConnectionString("DefaultConnection");
        var group = app.MapGroup("/api/employees").WithTags("Employees");

        // ZP-02 GET /api/employees
        group.MapGet("", async () => 
        {
            try{
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                
                //zapytanie SQL
                var sql = @"
                SELECT 
                    e.id, 
                    e.name, 
                    e.specialty
                FROM employees e
                ORDER BY e.id";
                await using var command = new NpgsqlCommand(sql, connection);
                await using var reader = await command.ExecuteReaderAsync();

                // odczytywanie wyników
                var employeesList = new List<object>();

                while (await reader.ReadAsync()){
                    employeesList.Add(new
                    {
                        id = reader.GetInt32(0),
                        name = reader.GetString(1),
                        specialty = reader.IsDBNull(2) ? "" : reader.GetString(2)
                    }
                    );

                }
            return Results.Ok(employeesList);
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

        // ZT-09 PUT /api/employees/{id}/schedule - ustawienie grafiku masażysty
        group.MapPut("/{id:int}/schedule", async (int id, EmployeeScheduleRequest req) =>
        {
            var validationError = ValidateSchedule(req);
            if (validationError is not null)
                return Results.BadRequest(new { code = "VALIDATION_ERROR", error = validationError });

            var from = TimeOnly.ParseExact(req.From, "HH:mm", CultureInfo.InvariantCulture);
            var to = TimeOnly.ParseExact(req.To, "HH:mm", CultureInfo.InvariantCulture);
            var breakFrom = TimeOnly.ParseExact(req.BreakFrom, "HH:mm", CultureInfo.InvariantCulture);
            var breakTo = TimeOnly.ParseExact(req.BreakTo, "HH:mm", CultureInfo.InvariantCulture);
            var days = req.Days.Distinct().Order().ToArray();
            var daysOff = req.DaysOff
                .Select(d => DateOnly.ParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture))
                .Distinct()
                .Order()
                .ToArray();

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();

            await using var transaction = await connection.BeginTransactionAsync();

            try
            {
                // sql
                var updateSql = @"
                    UPDATE employees
                    SET shift_start = @from,
                        shift_end = @to,
                        break_start = @breakFrom,
                        break_end = @breakTo
                    WHERE id = @id";

                await using (var cmd = new NpgsqlCommand(updateSql, connection, transaction))
                {
                    cmd.Parameters.AddWithValue("id", id);
                    cmd.Parameters.AddWithValue("from", from);
                    cmd.Parameters.AddWithValue("to", to);
                    cmd.Parameters.AddWithValue("breakFrom", breakFrom);
                    cmd.Parameters.AddWithValue("breakTo", breakTo);

                    // sprawdzenie, czy taki masażysta w ogóle istniał w bazie
                    var rowsAffected = await cmd.ExecuteNonQueryAsync();
                    if (rowsAffected == 0)
                    {
                        await transaction.RollbackAsync();
                        return Results.NotFound(new { code = "EMPLOYEE_NOT_FOUND", error = $"Masażysta o ID {id} nie istnieje." });
                    }
                }

                // czyszczenie starych dni pracy i dni wolnych, żeby dodać nowe od zera
                await using (var cmd = new NpgsqlCommand("DELETE FROM employee_work_days WHERE employee_id = @eId", connection, transaction))
                {
                    cmd.Parameters.AddWithValue("eId", id);
                    await cmd.ExecuteNonQueryAsync();
                }

                await using (var cmd = new NpgsqlCommand("DELETE FROM employee_off_days WHERE employee_id = @eId", connection, transaction))
                {
                    cmd.Parameters.AddWithValue("eId", id);
                    await cmd.ExecuteNonQueryAsync();
                }

                foreach (var day in days)
                {
                    var sqlDay = "INSERT INTO employee_work_days (employee_id, day_of_week) VALUES (@eId, @day)";
                    await using var cmd = new NpgsqlCommand(sqlDay, connection, transaction);
                    cmd.Parameters.AddWithValue("eId", id);
                    cmd.Parameters.AddWithValue("day", day);
                    await cmd.ExecuteNonQueryAsync();
                }

                foreach (var offDate in daysOff)
                {
                    var sqlOff = "INSERT INTO employee_off_days (employee_id, off_date) VALUES (@eId, @offDate)";
                    await using var cmd = new NpgsqlCommand(sqlOff, connection, transaction);
                    cmd.Parameters.AddWithValue("eId", id);
                    cmd.Parameters.AddWithValue("offDate", offDate);
                    await cmd.ExecuteNonQueryAsync();
                }

                await transaction.CommitAsync();
                return Results.Ok(new
                {
                    id,
                    from = from.ToString("HH:mm", CultureInfo.InvariantCulture),
                    to = to.ToString("HH:mm", CultureInfo.InvariantCulture),
                    breakFrom = breakFrom.ToString("HH:mm", CultureInfo.InvariantCulture),
                    breakTo = breakTo.ToString("HH:mm", CultureInfo.InvariantCulture),
                    days,
                    daysOff = daysOff.Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray()
                });
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                Console.WriteLine(ex);
                return Results.Json(
                    new { code = "INTERNAL_ERROR", error = "Wystąpił nieoczekiwany błąd serwera." },
                    statusCode: StatusCodes.Status500InternalServerError
                );
            }
        }).RequireAuthorization("ReceptionOnly");
    }

    // metoda walidująca
    private static string? ValidateSchedule(EmployeeScheduleRequest req)
    {
        if (!TimeOnly.TryParseExact(req.From, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from))
            return "Pole 'from' musi mieć format HH:MM.";
        if (!TimeOnly.TryParseExact(req.To, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to))
            return "Pole 'to' musi mieć format HH:MM.";
        if (to <= from)
            return "Godzina zakończenia pracy ('to') musi być późniejsza niż rozpoczęcia ('from').";

        if (!TimeOnly.TryParseExact(req.BreakFrom, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var breakFrom))
            return "Pole 'breakFrom' musi mieć format HH:MM.";
        if (!TimeOnly.TryParseExact(req.BreakTo, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var breakTo))
            return "Pole 'breakTo' musi mieć format HH:MM.";
        if (breakTo <= breakFrom)
            return "Koniec przerwy ('breakTo') musi być późniejszy niż jej początek ('breakFrom').";
        if (breakFrom < from || breakTo > to)
            return "Przerwa musi mieścić się w godzinach pracy.";

        if (req.Days is null)
            return "Pole 'days' jest wymagane (może być pustą tablicą []).";
        if (req.Days.Any(d => d < 0 || d > 6))
            return "Dni tygodnia muszą być liczbami z zakresu 0–6 (0 = niedziela, 6 = sobota).";

        if (req.DaysOff is null)
            return "Pole 'daysOff' jest wymagane (może być pustą tablicą []).";
        if (req.DaysOff.Any(d => !DateOnly.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)))
            return "Wszystkie daty w 'daysOff' muszą mieć format RRRR-MM-DD.";

        return null;
    }
}