using System.Globalization;
using BackEnd.Models;
using Npgsql;
namespace BackEnd.Endpoints;

public static class ReservationsEndpoints
{
    public static void MapReservationsEndpoints(this WebApplication app)
    {
        var connectionString = app.Configuration.GetConnectionString("DefaultConnection");
        var group = app.MapGroup("/api/reservations").WithTags("Reservations");

        // ZT-01 POST /api/reservations - utworzenie rezerwacji
        // TODO: dodać wymóg autoryzacji (role client, reception) oraz pobierać clientId i source z tokenu JWT
        group.MapPost("", async (CreateReservationRequest req) =>
        {
            var validationError = ValidateCreateReservation(req, out var parsedDate, out var parsedTime, out var voucherCode);
            if (validationError is not null)
                return Results.BadRequest(new { code = validationError.Value.Code, error = validationError.Value.Error });

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();

                // sprawdzenie, czy klient istnieje
                await using (var cmd = new NpgsqlCommand("SELECT 1 FROM clients WHERE id = @clientId", connection))
                {
                    cmd.Parameters.AddWithValue("clientId", req.ClientId);
                    if (await cmd.ExecuteScalarAsync() is null)
                        return Results.BadRequest(new { code = "INVALID_CLIENT", error = $"Klient o ID {req.ClientId} nie istnieje." });
                }

                // pobranie danych usługi (czas, cena, uprawnieni masażyści i gabinety)
                var serviceSql = @"
                    SELECT
                        s.duration_minutes,
                        s.price_gr,
                        COALESCE((SELECT array_agg(employee_id) FROM service_employees WHERE service_id = s.id), '{}') AS therapists,
                        COALESCE((SELECT array_agg(room_id) FROM service_rooms WHERE service_id = s.id), '{}') AS rooms
                    FROM services s
                    WHERE s.id = @serviceId";

                int durationMinutes;
                int priceGr;
                int[] allowedEmployees;
                int[] allowedRooms;

                await using (var cmd = new NpgsqlCommand(serviceSql, connection))
                {
                    cmd.Parameters.AddWithValue("serviceId", req.ServiceId);
                    await using var reader = await cmd.ExecuteReaderAsync();

                    if (!await reader.ReadAsync())
                        return Results.BadRequest(new { code = "INVALID_REFERENCE", error = $"Usługa o ID {req.ServiceId} nie istnieje." });

                    durationMinutes = reader.GetInt32(0);
                    priceGr = reader.GetInt32(1);
                    allowedEmployees = reader.GetFieldValue<int[]>(2);
                    allowedRooms = reader.GetFieldValue<int[]>(3);
                }

                // walidacja opcjonalnego employeeId i roomId (nie istnieje -> INVALID_REFERENCE, nie obsługuje usługi -> VALIDATION_ERROR)
                if (req.EmployeeId.HasValue)
                {
                    if (!allowedEmployees.Contains(req.EmployeeId.Value))
                    {
                        await using var checkCmd = new NpgsqlCommand("SELECT 1 FROM employees WHERE id = @id", connection);
                        checkCmd.Parameters.AddWithValue("id", req.EmployeeId.Value);
                        if (await checkCmd.ExecuteScalarAsync() is null)
                            return Results.BadRequest(new { code = "INVALID_REFERENCE", error = $"Masażysta o ID {req.EmployeeId.Value} nie istnieje." });

                        return Results.BadRequest(new { code = "VALIDATION_ERROR", error = "Wybrany masażysta nie wykonuje tej usługi." });
                    }

                    allowedEmployees = new[] { req.EmployeeId.Value };
                }

                if (req.RoomId.HasValue)
                {
                    if (!allowedRooms.Contains(req.RoomId.Value))
                    {
                        await using var checkCmd = new NpgsqlCommand("SELECT 1 FROM rooms WHERE id = @id", connection);
                        checkCmd.Parameters.AddWithValue("id", req.RoomId.Value);
                        if (await checkCmd.ExecuteScalarAsync() is null)
                            return Results.BadRequest(new { code = "INVALID_REFERENCE", error = $"Gabinet o ID {req.RoomId.Value} nie istnieje." });

                        return Results.BadRequest(new { code = "VALIDATION_ERROR", error = "Wybrany gabinet nie obsługuje tej usługi." });
                    }

                    allowedRooms = new[] { req.RoomId.Value };
                }

                if (allowedEmployees.Length == 0 || allowedRooms.Length == 0)
                    return Results.Conflict(new { code = "SLOT_CONFLICT", error = "Brak dostępnych zasobów do wykonania tej usługi." });

                var slotStart = ToMinutes(parsedTime);
                var slotEnd = slotStart + durationMinutes;

                // pobranie wszystkich aktywnych rezerwacji z tego dnia
                var reservations = new List<DayReservation>();
                var reservationsSql = @"
                    SELECT employee_id, room_id, start_time, duration_minutes
                    FROM reservations
                    WHERE reservation_date = @date AND status <> 'cancelled'";

                await using (var cmd = new NpgsqlCommand(reservationsSql, connection))
                {
                    cmd.Parameters.AddWithValue("date", parsedDate);
                    await using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        var startMin = ToMinutes(reader.GetFieldValue<TimeOnly>(2));
                        var duration = reader.GetInt32(3);
                        reservations.Add(new DayReservation(
                            EmployeeId: reader.GetInt32(0),
                            RoomId: reader.GetInt32(1),
                            StartMin: startMin,
                            EndMin: startMin + duration
                        ));
                    }
                }

                // wybór wolnego gabinetu (niezamkniętego i bez kolizji)
                var closedRooms = new HashSet<int>();
                var closedRoomsSql = @"
                    SELECT room_id
                    FROM rooms_closures
                    WHERE closed_date = @date AND room_id = ANY(@roomIds)";

                await using (var cmd = new NpgsqlCommand(closedRoomsSql, connection))
                {
                    cmd.Parameters.AddWithValue("date", parsedDate);
                    cmd.Parameters.AddWithValue("roomIds", allowedRooms);
                    await using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                        closedRooms.Add(reader.GetInt32(0));
                }

                var selectedRoomId = allowedRooms
                    .Where(r => !closedRooms.Contains(r))
                    .OrderBy(r => r)
                    .FirstOrDefault(room =>
                        !reservations.Any(r => r.RoomId == room && Overlaps(slotStart, slotEnd, r.StartMin, r.EndMin))
                    );

                if (selectedRoomId == 0)
                {
                    var errorMessage = req.RoomId.HasValue
                        ? "Wybrany gabinet jest zajęty lub zamknięty w tym terminie. Wybierz inny gabinet lub termin."
                        : "Brak wolnego gabinetu w wybranym terminie. Wybierz inny termin.";

                    return Results.Conflict(new { code = "SLOT_CONFLICT", error = errorMessage });
                }

                // wybór wolnego masażysty (pracuje tego dnia, bez urlopu, mieści się w zmianie, bez przerwy i kolizji; najmniej obciążony pierwszy)
                var dayOfWeek = (int)parsedDate.DayOfWeek;
                var workingEmployees = new List<WorkingEmployee>();
                var employeesSql = @"
                    SELECT e.id, e.shift_start, e.shift_end, e.break_start, e.break_end
                    FROM employees e
                    JOIN employee_work_days wd ON wd.employee_id = e.id AND wd.day_of_week = @dayOfWeek
                    WHERE e.id = ANY(@employeeIds)
                      AND e.shift_start IS NOT NULL
                      AND e.shift_end IS NOT NULL
                      AND NOT EXISTS (
                          SELECT 1 FROM employee_off_days od
                          WHERE od.employee_id = e.id AND od.off_date = @date
                      )
                    ORDER BY e.id";

                await using (var cmd = new NpgsqlCommand(employeesSql, connection))
                {
                    cmd.Parameters.AddWithValue("dayOfWeek", dayOfWeek);
                    cmd.Parameters.AddWithValue("employeeIds", allowedEmployees);
                    cmd.Parameters.AddWithValue("date", parsedDate);
                    await using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        workingEmployees.Add(new WorkingEmployee(
                            Id: reader.GetInt32(0),
                            ShiftStartMin: ToMinutes(reader.GetFieldValue<TimeOnly>(1)),
                            ShiftEndMin: ToMinutes(reader.GetFieldValue<TimeOnly>(2)),
                            BreakStartMin: reader.IsDBNull(3) ? null : ToMinutes(reader.GetFieldValue<TimeOnly>(3)),
                            BreakEndMin: reader.IsDBNull(4) ? null : ToMinutes(reader.GetFieldValue<TimeOnly>(4))
                        ));
                    }
                }

                var employeeLoad = reservations
                    .GroupBy(r => r.EmployeeId)
                    .ToDictionary(g => g.Key, g => g.Sum(r => r.EndMin - r.StartMin));

                var selectedEmployee = workingEmployees
                    .OrderBy(e => employeeLoad.GetValueOrDefault(e.Id, 0))
                    .ThenBy(e => e.Id)
                    .FirstOrDefault(emp =>
                        slotStart >= emp.ShiftStartMin &&
                        slotEnd <= emp.ShiftEndMin &&
                        !(emp.BreakStartMin.HasValue && emp.BreakEndMin.HasValue &&
                          Overlaps(slotStart, slotEnd, emp.BreakStartMin.Value, emp.BreakEndMin.Value)) &&
                        !reservations.Any(r => r.EmployeeId == emp.Id && Overlaps(slotStart, slotEnd, r.StartMin, r.EndMin))
                    );

                if (selectedEmployee is null)
                {
                    var errorMessage = req.EmployeeId.HasValue
                        ? "Wybrany masażysta ma już wizytę lub jest niedostępny w tym terminie. Wybierz inny termin."
                        : workingEmployees.Count == 0
                            ? "W wybranym dniu żaden uprawniony masażysta nie pracuje. Wybierz inny termin."
                            : "Brak wolnego masażysty w wybranym terminie. Wybierz inny termin.";

                    return Results.Conflict(new { code = "SLOT_CONFLICT", error = errorMessage });
                }

                // TODO: weryfikacja voucherCode w API Projektu D (422 INVALID_VOUCHER) i wyliczenie discountGr
                var discountGr = 0;
                var voucherSettlement = voucherCode is not null ? "PENDING" : null;
                var source = "web";

                // zapis rezerwacji do bazy (ograniczenia EXCLUDE chronią przed równoczesnymi kolizjami)
                var insertSql = @"
                    INSERT INTO reservations (
                        service_id, employee_id, room_id, client_id,
                        reservation_date, start_time, duration_minutes,
                        price_gr, discount_gr, status, source,
                        voucher_code, voucher_settlement
                    )
                    VALUES (
                        @serviceId, @employeeId, @roomId, @clientId,
                        @date, @startTime, @duration,
                        @priceGr, @discountGr, 'confirmed', @source,
                        @voucherCode, @voucherSettlement
                    )
                    RETURNING id";

                Guid newReservationId;
                await using (var cmd = new NpgsqlCommand(insertSql, connection))
                {
                    cmd.Parameters.AddWithValue("serviceId", req.ServiceId);
                    cmd.Parameters.AddWithValue("employeeId", selectedEmployee.Id);
                    cmd.Parameters.AddWithValue("roomId", selectedRoomId);
                    cmd.Parameters.AddWithValue("clientId", req.ClientId);
                    cmd.Parameters.AddWithValue("date", parsedDate);
                    cmd.Parameters.AddWithValue("startTime", parsedTime);
                    cmd.Parameters.AddWithValue("duration", durationMinutes);
                    cmd.Parameters.AddWithValue("priceGr", priceGr);
                    cmd.Parameters.AddWithValue("discountGr", discountGr);
                    cmd.Parameters.AddWithValue("source", source);
                    cmd.Parameters.AddWithValue("voucherCode", (object?)voucherCode ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("voucherSettlement", (object?)voucherSettlement ?? DBNull.Value);

                    newReservationId = (Guid)(await cmd.ExecuteScalarAsync())!;
                }

                return Results.Created($"/api/reservations/{newReservationId}", new
                {
                    id = newReservationId,
                    status = "confirmed",
                    serviceId = req.ServiceId,
                    employeeId = selectedEmployee.Id,
                    roomId = selectedRoomId,
                    date = parsedDate.ToString("yyyy-MM-dd"),
                    time = parsedTime.ToString("HH:mm"),
                    duration = durationMinutes,
                    price = priceGr / 100m,
                    discount = discountGr / 100m,
                    total = (priceGr - discountGr) / 100m,
                    source
                });
            }
            catch (PostgresException ex) when (ex.SqlState == "23P01")
            {
                return Results.Conflict(new { code = "SLOT_CONFLICT", error = "Wybrany termin został właśnie zajęty. Wybierz inny termin." });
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

    private static int ToMinutes(TimeOnly time) => time.Hour * 60 + time.Minute;

    private static bool Overlaps(int startA, int endA, int startB, int endB) =>
        startA < endB && startB < endA;

    private record WorkingEmployee(
        int Id,
        int ShiftStartMin,
        int ShiftEndMin,
        int? BreakStartMin,
        int? BreakEndMin
    );

    private record DayReservation(
        int EmployeeId,
        int RoomId,
        int StartMin,
        int EndMin
    );

    private static (string Code, string Error)? ValidateCreateReservation(
        CreateReservationRequest req,
        out DateOnly parsedDate,
        out TimeOnly parsedTime,
        out string? voucherCode)
    {
        parsedDate = default;
        parsedTime = default;
        voucherCode = null;

        if (req.ServiceId <= 0)
            return ("VALIDATION_ERROR", "Parametr serviceId musi być większy od zera.");

        if (req.ClientId <= 0)
            return ("INVALID_CLIENT", "Podano nieprawidłowy identyfikator klienta.");

        if (req.EmployeeId is <= 0)
            return ("VALIDATION_ERROR", "Parametr employeeId musi być większy od zera.");

        if (req.RoomId is <= 0)
            return ("VALIDATION_ERROR", "Parametr roomId musi być większy od zera.");

        if (string.IsNullOrWhiteSpace(req.Date) ||
            !DateOnly.TryParseExact(req.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsedDate))
        {
            return ("VALIDATION_ERROR", "Parametr date musi mieć format RRRR-MM-DD.");
        }

        if (string.IsNullOrWhiteSpace(req.Time) ||
            !TimeOnly.TryParseExact(req.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsedTime) ||
            parsedTime.Minute % 30 != 0)
        {
            return ("VALIDATION_ERROR", "Parametr time musi mieć format HH:MM w siatce co 30 minut.");
        }

        if (parsedDate.ToDateTime(parsedTime) <= DateTime.Now)
            return ("VALIDATION_ERROR", "Termin rezerwacji musi być w przyszłości.");

        voucherCode = string.IsNullOrWhiteSpace(req.VoucherCode) ? null : req.VoucherCode.Trim();
        if (voucherCode is not null && voucherCode.Length > 50)
            return ("VALIDATION_ERROR", "Kod vouchera może mieć maksymalnie 50 znaków.");

        return null;
    }
}