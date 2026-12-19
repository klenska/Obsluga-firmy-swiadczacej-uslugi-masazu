using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Npgsql;
namespace BackEnd.Endpoints;

public static class ReportsEndpoints
{
    public static void MapReportsEndpoints(this WebApplication app)
    {
        var connectionString = app.Configuration.GetConnectionString("DefaultConnection");
        var group = app.MapGroup("/api/reports")
            .WithTags("Reports")
            .RequireAuthorization("OwnerOnly");

        // ZT-14 GET /api/reports/summary - zestawienie czasu pracy masażystów i przychodów
        group.MapGet("/summary", async ([Required] string? from, [Required] string? to) =>
        {
            if (!TryParseDateRange(from, to, out var parsedFrom, out var parsedTo))
                return Results.BadRequest(new { code = "VALIDATION_ERROR", error = "Niepoprawny zakres dat." });

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();

                var sql = @"
                    SELECT
                        e.id,
                        e.name,
                        COUNT(r.id)::int AS completed_count,
                        COALESCE(SUM(r.duration_minutes), 0)::int AS total_duration_minutes,
                        COALESCE(SUM(r.price_gr - r.discount_gr), 0)::bigint AS revenue_gr
                    FROM employees e
                    LEFT JOIN reservations r
                        ON r.employee_id = e.id
                       AND r.status = 'completed'
                       AND r.reservation_date >= @from
                       AND r.reservation_date <= @to
                    GROUP BY e.id, e.name
                    ORDER BY e.id";

                var employees = new List<object>();
                var totalCompletedCount = 0;
                var totalDurationMinutes = 0;
                long totalRevenueGr = 0;

                await using (var cmd = new NpgsqlCommand(sql, connection))
                {
                    cmd.Parameters.AddWithValue("from", parsedFrom);
                    cmd.Parameters.AddWithValue("to", parsedTo);

                    await using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        var completedCount = reader.GetInt32(2);
                        var durationMinutes = reader.GetInt32(3);
                        var revenueGr = reader.GetInt64(4);

                        totalCompletedCount += completedCount;
                        totalDurationMinutes += durationMinutes;
                        totalRevenueGr += revenueGr;

                        employees.Add(new
                        {
                            employeeId = reader.GetInt32(0),
                            name = reader.GetString(1),
                            completedCount,
                            totalDurationMinutes = durationMinutes,
                            revenue = revenueGr / 100m
                        });
                    }
                }

                return Results.Ok(new
                {
                    from = parsedFrom.ToString("yyyy-MM-dd"),
                    to = parsedTo.ToString("yyyy-MM-dd"),
                    completedCount = totalCompletedCount,
                    totalDurationMinutes,
                    totalRevenue = totalRevenueGr / 100m,
                    employees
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
        });
    }

    private static bool TryParseDateRange(
        string? from,
        string? to,
        out DateOnly parsedFrom,
        out DateOnly parsedTo)
    {
        parsedFrom = default;
        parsedTo = default;

        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
            return false;

        if (!DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsedFrom))
            return false;

        if (!DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsedTo))
            return false;

        return parsedTo >= parsedFrom;
    }
}