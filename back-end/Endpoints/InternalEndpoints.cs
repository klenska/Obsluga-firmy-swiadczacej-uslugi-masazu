using Npgsql;
namespace BackEnd.Endpoints;

public static class InternalEndpoints
{
    public static void MapInternalEndpoints(this WebApplication app)
    {
        var connectionString = app.Configuration.GetConnectionString("DefaultConnection");
        var group = app.MapGroup("/internal").WithTags("Internal");

        // W-03 GET /internal/health - stan usługi dla monitoringu (svc-monitor)
        group.MapGet("/health", async () =>
        {
            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();

                await using var cmd = new NpgsqlCommand("SELECT 1", connection);
                await cmd.ExecuteScalarAsync();

                return Results.Ok(new { status = "ok" });
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
            {
                Console.WriteLine(ex);
                return Results.Json(
                    new { code = "SERVICE_UNAVAILABLE", error = "Usługa lub baza danych jest chwilowo niedostępna." },
                    statusCode: StatusCodes.Status503ServiceUnavailable
                );
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex);
                return Results.Json(
                    new { code = "INTERNAL_SERVER_ERROR", error = "Wystąpił nieoczekiwany błąd serwera." },
                    statusCode: StatusCodes.Status500InternalServerError
                );
            }
        }).RequireAuthorization("HealthReadScope");
    }
}