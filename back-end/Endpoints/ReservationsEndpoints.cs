using System.Globalization;
using BackEnd.Models;
using Npgsql;
using System.Security.Claims;
namespace BackEnd.Endpoints;

public static class ReservationsEndpoints
{
    public static void MapReservationsEndpoints(this WebApplication app)
    {
        var connectionString = app.Configuration.GetConnectionString("DefaultConnection");
        var group = app.MapGroup("/api/reservations").WithTags("Reservations");

        // ZT-01 POST /api/reservations - utworzenie rezerwacji
        group.MapPost("", async (CreateReservationRequest req, ClaimsPrincipal user) =>
        {
            int effectiveClientId;
            if (user.IsInRole("client"))
            {
                if (!TryGetTokenClientId(user, out var tokenClientId))
                    return Results.Json(
                        new { code = "FORBIDDEN_RESOURCE", error = "Konto klienta nie jest powiązane z kartoteką." },
                        statusCode: StatusCodes.Status403Forbidden
                    );

                if (req.ClientId.HasValue && req.ClientId.Value != tokenClientId)
                    return Results.Json(
                        new { code = "FORBIDDEN_RESOURCE", error = "Możesz tworzyć rezerwacje wyłącznie dla siebie." },
                        statusCode: StatusCodes.Status403Forbidden
                    );

                effectiveClientId = tokenClientId;
            }
            else
            {
                if (req.ClientId is null or <= 0)
                    return Results.BadRequest(new { code = "INVALID_CLIENT", error = "Podano nieprawidłowy identyfikator klienta." });

                effectiveClientId = req.ClientId.Value;
            }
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
                    cmd.Parameters.AddWithValue("clientId", effectiveClientId);
                    if (await cmd.ExecuteScalarAsync() is null)
                        return Results.BadRequest(new { code = "INVALID_CLIENT", error = $"Klient o ID {effectiveClientId} nie istnieje." });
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
                    cmd.Parameters.AddWithValue("clientId", effectiveClientId);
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
        }).RequireAuthorization("ClientOrReception");

        // ZT-02 GET /api/reservations - lista rezerwacji z filtrami
        group.MapGet("", async (string? date, int? clientId, string? status, ClaimsPrincipal user) =>
        {
            var validationError = ValidateListReservations(date, clientId, status, out var parsedDate, out var normalizedStatus);
            if (validationError is not null)
                return Results.BadRequest(new { code = "VALIDATION_ERROR", error = validationError });
            int? effectiveClientId = clientId;
            if (user.IsInRole("client"))
            {
                if (!TryGetTokenClientId(user, out var tokenClientId))
                    return Results.Json(
                        new { code = "FORBIDDEN_RESOURCE", error = "Konto klienta nie jest powiązane z kartoteką." },
                        statusCode: StatusCodes.Status403Forbidden
                    );

                if (clientId.HasValue && clientId.Value != tokenClientId)
                    return Results.Json(
                        new { code = "FORBIDDEN_RESOURCE", error = "Możesz przeglądać tylko własne rezerwacje." },
                        statusCode: StatusCodes.Status403Forbidden
                    );

                effectiveClientId = tokenClientId;
            }
            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();

                var conditions = new List<string>();
                await using var cmd = new NpgsqlCommand { Connection = connection };

                if (parsedDate.HasValue)
                {
                    conditions.Add("reservation_date = @date");
                    cmd.Parameters.AddWithValue("date", parsedDate.Value);
                }

                if (effectiveClientId.HasValue)
                {
                    conditions.Add("client_id = @clientId");
                    cmd.Parameters.AddWithValue("clientId", effectiveClientId.Value);
                }

                if (normalizedStatus is not null)
                {
                    conditions.Add("status = @status");
                    cmd.Parameters.AddWithValue("status", normalizedStatus);
                }

                var whereClause = conditions.Count > 0 ? "WHERE " + string.Join(" AND ", conditions) : "";
                cmd.CommandText = $@"
                    SELECT id, service_id, client_id, employee_id, room_id, reservation_date, start_time, status
                    FROM reservations
                    {whereClause}
                    ORDER BY reservation_date, start_time, id";

                var list = new List<object>();
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    list.Add(new
                    {
                        id = reader.GetGuid(0),
                        serviceId = reader.GetInt32(1),
                        clientId = reader.GetInt32(2),
                        employeeId = reader.GetInt32(3),
                        roomId = reader.GetInt32(4),
                        date = reader.GetFieldValue<DateOnly>(5).ToString("yyyy-MM-dd"),
                        time = reader.GetFieldValue<TimeOnly>(6).ToString("HH:mm"),
                        status = reader.GetString(7)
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
        }).RequireAuthorization("ClientReceptionOrOwner");

        // ZT-03 GET /api/reservations/{id} - szczegóły rezerwacji
        group.MapGet("/{id}", async (string id, ClaimsPrincipal user) =>
        {
            if (!Guid.TryParse(id, out var reservationId))
                return Results.BadRequest(new { code = "VALIDATION_ERROR", error = "Podany identyfikator rezerwacji jest nieprawidłowy." });

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();

                var sql = @"
                    SELECT
                        id, status, service_id, client_id, employee_id, room_id,
                        reservation_date, start_time, duration_minutes,
                        price_gr, discount_gr, source, voucher_code, voucher_settlement
                    FROM reservations
                    WHERE id = @id";

                await using var cmd = new NpgsqlCommand(sql, connection);
                cmd.Parameters.AddWithValue("id", reservationId);
                await using var reader = await cmd.ExecuteReaderAsync();

                if (!await reader.ReadAsync())
                    return Results.NotFound(new { code = "RESERVATION_NOT_FOUND", error = $"Rezerwacja o ID {reservationId} nie istnieje." });

                var reservationClientId = reader.GetInt32(3);
                if (user.IsInRole("client"))
                {
                    if (!TryGetTokenClientId(user, out var tokenClientId) || reservationClientId != tokenClientId)
                        return Results.Json(
                            new { code = "FORBIDDEN_RESOURCE", error = "Możesz przeglądać tylko własne rezerwacje." },
                            statusCode: StatusCodes.Status403Forbidden
                        );
                }

                var priceGr = reader.GetInt32(9);
                var discountGr = reader.GetInt32(10);

                return Results.Ok(new
                {
                    id = reader.GetGuid(0),
                    status = reader.GetString(1),
                    serviceId = reader.GetInt32(2),
                    clientId = reader.GetInt32(3),
                    employeeId = reader.GetInt32(4),
                    roomId = reader.GetInt32(5),
                    date = reader.GetFieldValue<DateOnly>(6).ToString("yyyy-MM-dd"),
                    time = reader.GetFieldValue<TimeOnly>(7).ToString("HH:mm"),
                    duration = reader.GetInt32(8),
                    price = priceGr / 100m,
                    discount = discountGr / 100m,
                    total = (priceGr - discountGr) / 100m,
                    source = reader.GetString(11),
                    voucherCode = reader.IsDBNull(12) ? null : reader.GetString(12),
                    voucherSettlement = reader.IsDBNull(13) ? null : reader.GetString(13)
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
        }).RequireAuthorization("ClientReceptionOrOwner");

        // ZT-04 PATCH /api/reservations/{id} - przełożenie wizyty
        group.MapPatch("/{id}", async (string id, RescheduleReservationRequest req) =>
        {
            if (!Guid.TryParse(id, out var reservationId))
                return Results.BadRequest(new { code = "VALIDATION_ERROR", error = "Podany identyfikator rezerwacji jest nieprawidłowy." });

            var validationError = ValidateRescheduleReservation(req, out var parsedDate, out var parsedTime);
            if (validationError is not null)
                return Results.BadRequest(new { code = "VALIDATION_ERROR", error = validationError });

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();

                // pobranie aktualnych danych rezerwacji
                string status, source;
                int serviceId, clientId, currentEmployeeId, currentRoomId, durationMinutes, priceGr, discountGr;
                string? voucherCode, voucherSettlement;

                var selectSql = @"
                    SELECT
                        status, service_id, client_id, employee_id, room_id,
                        duration_minutes, price_gr, discount_gr, source, voucher_code, voucher_settlement
                    FROM reservations
                    WHERE id = @id";

                await using (var cmd = new NpgsqlCommand(selectSql, connection))
                {
                    cmd.Parameters.AddWithValue("id", reservationId);
                    await using var reader = await cmd.ExecuteReaderAsync();

                    if (!await reader.ReadAsync())
                        return Results.NotFound(new { code = "RESERVATION_NOT_FOUND", error = $"Rezerwacja o ID {reservationId} nie istnieje." });

                    status = reader.GetString(0);
                    serviceId = reader.GetInt32(1);
                    clientId = reader.GetInt32(2);
                    currentEmployeeId = reader.GetInt32(3);
                    currentRoomId = reader.GetInt32(4);
                    durationMinutes = reader.GetInt32(5);
                    priceGr = reader.GetInt32(6);
                    discountGr = reader.GetInt32(7);
                    source = reader.GetString(8);
                    voucherCode = reader.IsDBNull(9) ? null : reader.GetString(9);
                    voucherSettlement = reader.IsDBNull(10) ? null : reader.GetString(10);
                }

                if (status != "confirmed")
                    return Results.Conflict(new { code = "INVALID_STATE", error = "Można przełożyć wyłącznie potwierdzoną wizytę." });

                // jeśli wskazano masażystę lub gabinet, sprawdzamy istnienie i uprawnienia do usługi
                if (req.EmployeeId.HasValue)
                {
                    await using var empCmd = new NpgsqlCommand(@"
                        SELECT
                            EXISTS(SELECT 1 FROM employees WHERE id = @empId),
                            EXISTS(SELECT 1 FROM service_employees WHERE service_id = @serviceId AND employee_id = @empId)", connection);
                    empCmd.Parameters.AddWithValue("empId", req.EmployeeId.Value);
                    empCmd.Parameters.AddWithValue("serviceId", serviceId);

                    await using var r = await empCmd.ExecuteReaderAsync();
                    await r.ReadAsync();
                    if (!r.GetBoolean(0))
                        return Results.BadRequest(new { code = "INVALID_REFERENCE", error = $"Masażysta o ID {req.EmployeeId.Value} nie istnieje." });
                    if (!r.GetBoolean(1))
                        return Results.BadRequest(new { code = "VALIDATION_ERROR", error = "Wybrany masażysta nie wykonuje tej usługi." });
                }

                if (req.RoomId.HasValue)
                {
                    await using var roomCmd = new NpgsqlCommand(@"
                        SELECT
                            EXISTS(SELECT 1 FROM rooms WHERE id = @roomId),
                            EXISTS(SELECT 1 FROM service_rooms WHERE service_id = @serviceId AND room_id = @roomId)", connection);
                    roomCmd.Parameters.AddWithValue("roomId", req.RoomId.Value);
                    roomCmd.Parameters.AddWithValue("serviceId", serviceId);

                    await using var r = await roomCmd.ExecuteReaderAsync();
                    await r.ReadAsync();
                    if (!r.GetBoolean(0))
                        return Results.BadRequest(new { code = "INVALID_REFERENCE", error = $"Gabinet o ID {req.RoomId.Value} nie istnieje." });
                    if (!r.GetBoolean(1))
                        return Results.BadRequest(new { code = "VALIDATION_ERROR", error = "Wybrany gabinet nie obsługuje tej usługi." });
                }

                // dobór wolnej pary (masażysta, gabinet) z wykluczeniem samej przekładanej rezerwacji
                var slotSql = @"
                    SELECT e.id, rm.id
                    FROM employees e
                    JOIN service_employees se ON se.employee_id = e.id AND se.service_id = @serviceId
                    JOIN employee_work_days wd ON wd.employee_id = e.id AND wd.day_of_week = @dayOfWeek
                    CROSS JOIN rooms rm
                    JOIN service_rooms sr ON sr.room_id = rm.id AND sr.service_id = @serviceId
                    WHERE (@reqEmpId IS NULL OR e.id = @reqEmpId)
                      AND (@reqRoomId IS NULL OR rm.id = @reqRoomId)
                      AND e.shift_start <= @startTime
                      AND (@date + @startTime + make_interval(mins => @duration)) <= (@date + e.shift_end)
                      AND (
                          e.break_start IS NULL OR e.break_end IS NULL
                          OR (@date + @startTime + make_interval(mins => @duration)) <= (@date + e.break_start)
                          OR (@date + @startTime) >= (@date + e.break_end)
                      )
                      AND NOT EXISTS (
                          SELECT 1 FROM employee_off_days edo
                          WHERE edo.employee_id = e.id AND edo.off_date = @date
                      )
                      AND NOT EXISTS (
                          SELECT 1 FROM rooms_closures rc
                          WHERE rc.room_id = rm.id AND rc.closed_date = @date
                      )
                      AND NOT EXISTS (
                          SELECT 1 FROM reservations r
                          WHERE r.id <> @reservationId
                            AND r.status <> 'cancelled'
                            AND r.reservation_date = @date
                            AND (r.employee_id = e.id OR r.room_id = rm.id)
                            AND (r.reservation_date + r.start_time) < (@date + @startTime + make_interval(mins => @duration))
                            AND (r.reservation_date + r.start_time + make_interval(mins => r.duration_minutes)) > (@date + @startTime)
                      )
                    ORDER BY (e.id = @curEmpId) DESC, (rm.id = @curRoomId) DESC, e.id, rm.id
                    LIMIT 1";

                int assignedEmployeeId, assignedRoomId;
                await using (var slotCmd = new NpgsqlCommand(slotSql, connection))
                {
                    slotCmd.Parameters.AddWithValue("serviceId", serviceId);
                    slotCmd.Parameters.AddWithValue("dayOfWeek", (int)parsedDate.DayOfWeek);
                    slotCmd.Parameters.Add(new NpgsqlParameter("reqEmpId", NpgsqlTypes.NpgsqlDbType.Integer)
                    {
                        Value = (object?)req.EmployeeId ?? DBNull.Value
                    });
                    slotCmd.Parameters.Add(new NpgsqlParameter("reqRoomId", NpgsqlTypes.NpgsqlDbType.Integer)
                    {
                        Value = (object?)req.RoomId ?? DBNull.Value
                    });
                    slotCmd.Parameters.AddWithValue("date", parsedDate);
                    slotCmd.Parameters.AddWithValue("startTime", parsedTime);
                    slotCmd.Parameters.AddWithValue("duration", durationMinutes);
                    slotCmd.Parameters.AddWithValue("reservationId", reservationId);
                    slotCmd.Parameters.AddWithValue("curEmpId", currentEmployeeId);
                    slotCmd.Parameters.AddWithValue("curRoomId", currentRoomId);

                    await using var slotReader = await slotCmd.ExecuteReaderAsync();
                    if (!await slotReader.ReadAsync())
                        return Results.Conflict(new { code = "SLOT_CONFLICT", error = "Wybrany termin nie jest dostępny." });

                    assignedEmployeeId = slotReader.GetInt32(0);
                    assignedRoomId = slotReader.GetInt32(1);
                }

                // aktualizacja rezerwacji
                var updateSql = @"
                    UPDATE reservations
                    SET employee_id = @employeeId,
                        room_id = @roomId,
                        reservation_date = @date,
                        start_time = @startTime
                    WHERE id = @id";

                await using (var updateCmd = new NpgsqlCommand(updateSql, connection))
                {
                    updateCmd.Parameters.AddWithValue("employeeId", assignedEmployeeId);
                    updateCmd.Parameters.AddWithValue("roomId", assignedRoomId);
                    updateCmd.Parameters.AddWithValue("date", parsedDate);
                    updateCmd.Parameters.AddWithValue("startTime", parsedTime);
                    updateCmd.Parameters.AddWithValue("id", reservationId);

                    await updateCmd.ExecuteNonQueryAsync();
                }

                return Results.Ok(new
                {
                    id = reservationId,
                    status,
                    serviceId,
                    clientId,
                    employeeId = assignedEmployeeId,
                    roomId = assignedRoomId,
                    date = parsedDate.ToString("yyyy-MM-dd"),
                    time = parsedTime.ToString("HH:mm"),
                    duration = durationMinutes,
                    price = priceGr / 100m,
                    discount = discountGr / 100m,
                    total = (priceGr - discountGr) / 100m,
                    source,
                    voucherCode,
                    voucherSettlement
                });
            }
            catch (PostgresException ex) when (ex.SqlState == "23P01")
            {
                return Results.Conflict(new { code = "SLOT_CONFLICT", error = "Wybrany termin został właśnie zajęty." });
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex);
                return Results.Json(
                    new { code = "INTERNAL_ERROR", error = "Wystąpił nieoczekiwany błąd serwera." },
                    statusCode: StatusCodes.Status500InternalServerError
                );
            }
        }).RequireAuthorization("ReceptionOnly");

        // ZT-05 DELETE /api/reservations/{id} - anulowanie rezerwacji
        group.MapDelete("/{id}", async (string id, ClaimsPrincipal user) =>
        {
            if (!Guid.TryParse(id, out var reservationId))
                return Results.BadRequest(new { code = "VALIDATION_ERROR", error = "Podany identyfikator rezerwacji jest nieprawidłowy." });

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();

                string currentStatus;
                int reservationClientId;
                DateOnly reservationDate;
                TimeOnly startTime;

                await using (var cmd = new NpgsqlCommand(
                    "SELECT status, client_id, reservation_date, start_time FROM reservations WHERE id = @id",
                    connection))
                {
                    cmd.Parameters.AddWithValue("id", reservationId);
                    await using var reader = await cmd.ExecuteReaderAsync();

                    if (!await reader.ReadAsync())
                        return Results.NotFound(new { code = "RESERVATION_NOT_FOUND", error = $"Rezerwacja o ID {reservationId} nie istnieje." });

                    currentStatus = reader.GetString(0);
                    reservationClientId = reader.GetInt32(1);
                    reservationDate = reader.GetFieldValue<DateOnly>(2);
                    startTime = reader.GetFieldValue<TimeOnly>(3);
                }

                if (user.IsInRole("client"))
                {
                    if (!TryGetTokenClientId(user, out var tokenClientId) || reservationClientId != tokenClientId)
                        return Results.Json(
                            new { code = "FORBIDDEN_RESOURCE", error = "Możesz anulować tylko własne rezerwacje." },
                            statusCode: StatusCodes.Status403Forbidden
                        );
                }

                if (currentStatus == "cancelled")
                    return Results.Ok(new { id = reservationId, status = "cancelled" });

                if (currentStatus != "confirmed")
                    return Results.Conflict(new { code = "INVALID_STATE", error = "Nie można anulować wizyty, która została już wykonana lub oznaczona jako nieobecność." });

                // reguł 24h dla klienta
                if (user.IsInRole("client") && reservationDate.ToDateTime(startTime) < DateTime.Now.AddHours(24))
                    return Results.Conflict(new
                    {
                        code = "CANCELLATION_TOO_LATE",
                        error = "Klient może anulować rezerwację najpóźniej na 24 godziny przed wizytą."
                    });

                await using (var cmd = new NpgsqlCommand("UPDATE reservations SET status = 'cancelled' WHERE id = @id", connection))
                {
                    cmd.Parameters.AddWithValue("id", reservationId);
                    await cmd.ExecuteNonQueryAsync();
                }

                return Results.Ok(new { id = reservationId, status = "cancelled" });
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex);
                return Results.Json(
                    new { code = "INTERNAL_ERROR", error = "Wystąpił nieoczekiwany błąd serwera." },
                    statusCode: StatusCodes.Status500InternalServerError
                );
            }
        }).RequireAuthorization("ClientOrReception");

        // ZT-06 PUT /api/reservations/{id}/status - oznaczenie wizyty jako wykonanej lub nieobecności
        group.MapPut("/{id}/status", async (string id, UpdateReservationStatusRequest req) =>
        {
            if (!Guid.TryParse(id, out var reservationId))
                return Results.BadRequest(new { code = "VALIDATION_ERROR", error = "Podany identyfikator rezerwacji jest nieprawidłowy." });

            var newStatus = req.Status?.Trim();
            if (string.IsNullOrWhiteSpace(newStatus) || !AllowedUpdateStatuses.Contains(newStatus))
                return Results.BadRequest(new { code = "VALIDATION_ERROR", error = "Parametr status musi mieć wartość 'completed' lub 'no_show'." });

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();

                string? currentStatus;
                await using (var cmd = new NpgsqlCommand("SELECT status FROM reservations WHERE id = @id", connection))
                {
                    cmd.Parameters.AddWithValue("id", reservationId);
                    currentStatus = (await cmd.ExecuteScalarAsync()) as string;
                }

                if (currentStatus is null)
                    return Results.NotFound(new { code = "RESERVATION_NOT_FOUND", error = $"Rezerwacja o ID {reservationId} nie istnieje." });

                if (currentStatus == newStatus)
                    return Results.Ok(new { id = reservationId, status = newStatus });

                if (currentStatus != "confirmed")
                    return Results.Conflict(new { code = "INVALID_STATE", error = $"Nie można zmienić statusu rezerwacji ze stanu '{currentStatus}' na '{newStatus}'." });

                await using (var cmd = new NpgsqlCommand("UPDATE reservations SET status = @status WHERE id = @id", connection))
                {
                    cmd.Parameters.AddWithValue("status", newStatus);
                    cmd.Parameters.AddWithValue("id", reservationId);
                    await cmd.ExecuteNonQueryAsync();
                }

                return Results.Ok(new { id = reservationId, status = newStatus });
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex);
                return Results.Json(
                    new { code = "INTERNAL_ERROR", error = "Wystąpił nieoczekiwany błąd serwera." },
                    statusCode: StatusCodes.Status500InternalServerError
                );
            }
        }).RequireAuthorization("ReceptionOnly");


    }
    

    private static int ToMinutes(TimeOnly time) => time.Hour * 60 + time.Minute;

    private static bool Overlaps(int startA, int endA, int startB, int endB) =>
        startA < endB && startB < endA;

    private static bool TryGetTokenClientId(ClaimsPrincipal user, out int clientId) =>
        int.TryParse(user.FindFirst("sub")?.Value, out clientId) && clientId > 0;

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

    private static readonly string[] AllowedStatuses = ["confirmed", "completed", "cancelled", "no_show"];
    private static readonly string[] AllowedUpdateStatuses = ["completed", "no_show"];

    private static string? ValidateListReservations(
        string? date,
        int? clientId,
        string? status,
        out DateOnly? parsedDate,
        out string? normalizedStatus)
    {
        parsedDate = null;
        normalizedStatus = null;

        if (!string.IsNullOrWhiteSpace(date))
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                return "Parametr date musi mieć format RRRR-MM-DD.";

            parsedDate = d;
        }

        if (clientId is <= 0)
            return "Parametr clientId musi być większy od zera.";

        if (!string.IsNullOrWhiteSpace(status))
        {
            var trimmed = status.Trim();
            if (!AllowedStatuses.Contains(trimmed))
                return "Parametr status musi mieć jedną z wartości: confirmed, completed, cancelled, no_show.";

            normalizedStatus = trimmed;
        }

        return null;
    }

    private static string? ValidateRescheduleReservation(
        RescheduleReservationRequest req,
        out DateOnly parsedDate,
        out TimeOnly parsedTime)
    {
        parsedDate = default;
        parsedTime = default;

        if (string.IsNullOrWhiteSpace(req.Date)
            || !DateOnly.TryParseExact(req.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsedDate))
            return "Parametr date musi mieć format RRRR-MM-DD.";

        if (string.IsNullOrWhiteSpace(req.Time)
            || !TimeOnly.TryParseExact(req.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsedTime)
            || parsedTime.Minute % 30 != 0)
            return "Parametr time musi mieć format HH:MM w siatce co 30 minut.";

        if (parsedDate.ToDateTime(parsedTime) <= DateTime.Now)
            return "Nowy termin wizyty musi być w przyszłości.";

        if (req.EmployeeId is <= 0)
            return "Parametr employeeId musi być większy od zera.";

        if (req.RoomId is <= 0)
            return "Parametr roomId musi być większy od zera.";

        return null;
    }
}