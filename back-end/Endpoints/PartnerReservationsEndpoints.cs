using System.Globalization;
using System.Security.Claims;
using System.Text.RegularExpressions;
using BackEnd.Models;
using Npgsql;
namespace BackEnd.Endpoints;

public static class PartnerReservationsEndpoints
{
    private static readonly string[] AllowedPartners = ["B", "C", "D"];

    private static readonly Regex EmailRegex = new(
        @"^[^@\s]+@[^@\s]+\.[^@\s]+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PhoneRegex = new(
        @"^\+?[\d\s\-()]{7,30}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static void MapPartnerReservationsEndpoints(this WebApplication app)
    {
        var connectionString = app.Configuration.GetConnectionString("DefaultConnection");
        var group = app.MapGroup("/api/partner/reservations")
            .WithTags("Partner Reservations")
            .RequireAuthorization("PartnerOnly");

        // ZT-15 POST /api/partner/reservations - utworzenie rezerwacji przez partnera B/C/D
        group.MapPost("", async (CreatePartnerReservationRequest req, ClaimsPrincipal user) =>
        {
            if (!TryGetPartnerId(user, out var partnerId))
                return Results.Json(
                    new { code = "FORBIDDEN_ROLE", error = "Token nie zawiera poprawnego identyfikatora partnera (B, C lub D)." },
                    statusCode: StatusCodes.Status403Forbidden
                );

            var validationError = ValidateCreatePartnerReservation(
                req,
                out var parsedDate,
                out var parsedTime,
                out var externalRef,
                out var customerName,
                out var customerEmail,
                out var customerPhone,
                out var voucherCode);

            if (validationError is not null)
                return Results.BadRequest(new { code = validationError.Value.Code, error = validationError.Value.Error });

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();

                // sprawdzenie idempotencji (partnerId + externalRef) przed szukaniem wolnego terminu
                var idempotencyResult = await CheckExistingPartnerReservationAsync(
                    connection, partnerId, externalRef, req, parsedDate, parsedTime, customerEmail, voucherCode);

                if (idempotencyResult is not null)
                    return idempotencyResult;

                // pobranie danych usługi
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

                // walidacja opcjonalnego employeeId i roomId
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

                // aktywne rezerwacje w danym dniu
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

                // wybór wolnego gabinetu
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

                // wybór wolnego masażysty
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

                // zapis klienta (jeśli nie istnieje) + zapis rezerwacji w jednej transakcji
                await using var transaction = await connection.BeginTransactionAsync();
                try
                {
                    int clientId;
                    await using (var findClientCmd = new NpgsqlCommand(
                        "SELECT id FROM clients WHERE LOWER(email) = @email", connection, transaction))
                    {
                        findClientCmd.Parameters.AddWithValue("email", customerEmail);
                        var existingClientId = await findClientCmd.ExecuteScalarAsync();

                        if (existingClientId is int foundId)
                        {
                            clientId = foundId;
                        }
                        else
                        {
                            await using var insertClientCmd = new NpgsqlCommand(@"
                                INSERT INTO clients (name, email, phone)
                                VALUES (@name, @email, @phone)
                                RETURNING id", connection, transaction);

                            insertClientCmd.Parameters.AddWithValue("name", customerName);
                            insertClientCmd.Parameters.AddWithValue("email", customerEmail);
                            insertClientCmd.Parameters.AddWithValue("phone", (object?)customerPhone ?? DBNull.Value);

                            clientId = (int)(await insertClientCmd.ExecuteScalarAsync())!;
                        }
                    }

                    // TODO: weryfikacja voucherCode w API Projektu D (422 INVALID_VOUCHER)
                    var discountGr = 0;
                    var voucherSettlement = voucherCode is not null ? "PENDING" : null;

                    var insertSql = @"
                        INSERT INTO reservations (
                            service_id, employee_id, room_id, client_id,
                            reservation_date, start_time, duration_minutes,
                            price_gr, discount_gr, status, source, external_ref,
                            voucher_code, voucher_settlement
                        )
                        VALUES (
                            @serviceId, @employeeId, @roomId, @clientId,
                            @date, @startTime, @duration,
                            @priceGr, @discountGr, 'confirmed', @source, @externalRef,
                            @voucherCode, @voucherSettlement
                        )
                        RETURNING id";

                    Guid newReservationId;
                    await using (var cmd = new NpgsqlCommand(insertSql, connection, transaction))
                    {
                        cmd.Parameters.AddWithValue("serviceId", req.ServiceId);
                        cmd.Parameters.AddWithValue("employeeId", selectedEmployee.Id);
                        cmd.Parameters.AddWithValue("roomId", selectedRoomId);
                        cmd.Parameters.AddWithValue("clientId", clientId);
                        cmd.Parameters.AddWithValue("date", parsedDate);
                        cmd.Parameters.AddWithValue("startTime", parsedTime);
                        cmd.Parameters.AddWithValue("duration", durationMinutes);
                        cmd.Parameters.AddWithValue("priceGr", priceGr);
                        cmd.Parameters.AddWithValue("discountGr", discountGr);
                        cmd.Parameters.AddWithValue("source", partnerId);
                        cmd.Parameters.AddWithValue("externalRef", externalRef);
                        cmd.Parameters.AddWithValue("voucherCode", (object?)voucherCode ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("voucherSettlement", (object?)voucherSettlement ?? DBNull.Value);

                        newReservationId = (Guid)(await cmd.ExecuteScalarAsync())!;
                    }

                    await transaction.CommitAsync();

                    return Results.Created($"/api/partner/reservations/{newReservationId}", new
                    {
                        id = newReservationId,
                        status = "confirmed",
                        serviceId = req.ServiceId,
                        employeeId = selectedEmployee.Id,
                        roomId = selectedRoomId,
                        date = parsedDate.ToString("yyyy-MM-dd"),
                        time = parsedTime.ToString("HH:mm"),
                        externalRef,
                        source = partnerId
                    });
                }
                catch (PostgresException ex) when (ex.SqlState == "23505" && ex.ConstraintName == "reservations_partner_ref_unique")
                {
                    await transaction.RollbackAsync();
                    var concurrentResult = await CheckExistingPartnerReservationAsync(
                        connection, partnerId, externalRef, req, parsedDate, parsedTime, customerEmail, voucherCode);

                    return concurrentResult ?? Results.Conflict(new
                    {
                        code = "EXTERNAL_REF_CONFLICT",
                        error = "Podany externalRef został już użyty dla innej rezerwacji."
                    });
                }
                catch (PostgresException ex) when (ex.SqlState == "23P01")
                {
                    await transaction.RollbackAsync();
                    return Results.Conflict(new { code = "SLOT_CONFLICT", error = "Wybrany termin został właśnie zajęty. Wybierz inny termin." });
                }
                catch
                {
                    await transaction.RollbackAsync();
                    throw;
                }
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

        // ZT-16 GET /api/partner/reservations/{id} - odczyt statusu rezerwacji partnera
        group.MapGet("/{id}", async (string id, ClaimsPrincipal user) =>
        {
            if (!TryGetPartnerId(user, out var partnerId))
                return Results.Json(
                    new { code = "FORBIDDEN_ROLE", error = "Token nie zawiera poprawnego identyfikatora partnera (B, C lub D)." },
                    statusCode: StatusCodes.Status403Forbidden
                );

            if (!Guid.TryParse(id, out var reservationId))
                return Results.BadRequest(new { code = "VALIDATION_ERROR", error = "Podany identyfikator rezerwacji jest nieprawidłowy." });

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();

                var sql = @"
                    SELECT id, status, service_id, employee_id, room_id, reservation_date, start_time, external_ref, source
                    FROM reservations
                    WHERE id = @id";

                await using var cmd = new NpgsqlCommand(sql, connection);
                cmd.Parameters.AddWithValue("id", reservationId);
                await using var reader = await cmd.ExecuteReaderAsync();

                if (!await reader.ReadAsync())
                    return Results.NotFound(new { code = "RESERVATION_NOT_FOUND", error = $"Rezerwacja o ID {reservationId} nie istnieje." });

                var source = reader.GetString(8);
                if (!string.Equals(source, partnerId, StringComparison.Ordinal))
                    return Results.Json(
                        new { code = "FORBIDDEN_RESOURCE", error = "Rezerwacja należy do innego partnera lub nie pochodzi z integracji partnerskiej." },
                        statusCode: StatusCodes.Status403Forbidden
                    );

                return Results.Ok(new
                {
                    id = reader.GetGuid(0),
                    status = reader.GetString(1),
                    serviceId = reader.GetInt32(2),
                    employeeId = reader.GetInt32(3),
                    roomId = reader.GetInt32(4),
                    date = reader.GetFieldValue<DateOnly>(5).ToString("yyyy-MM-dd"),
                    time = reader.GetFieldValue<TimeOnly>(6).ToString("HH:mm"),
                    externalRef = reader.IsDBNull(7) ? null : reader.GetString(7),
                    source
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

        // ZT-17 DELETE /api/partner/reservations/{id} - anulowanie rezerwacji partnera (także kompensacja INT-03)
        group.MapDelete("/{id}", async (string id, ClaimsPrincipal user) =>
        {
            if (!TryGetPartnerId(user, out var partnerId))
                return Results.Json(
                    new { code = "FORBIDDEN_ROLE", error = "Token nie zawiera poprawnego identyfikatora partnera (B, C lub D)." },
                    statusCode: StatusCodes.Status403Forbidden
                );

            if (!Guid.TryParse(id, out var reservationId))
                return Results.BadRequest(new { code = "VALIDATION_ERROR", error = "Podany identyfikator rezerwacji jest nieprawidłowy." });

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();

                string currentStatus;
                string source;

                await using (var cmd = new NpgsqlCommand(
                    "SELECT status, source FROM reservations WHERE id = @id", connection))
                {
                    cmd.Parameters.AddWithValue("id", reservationId);
                    await using var reader = await cmd.ExecuteReaderAsync();

                    if (!await reader.ReadAsync())
                        return Results.NotFound(new { code = "RESERVATION_NOT_FOUND", error = $"Rezerwacja o ID {reservationId} nie istnieje." });

                    currentStatus = reader.GetString(0);
                    source = reader.GetString(1);
                }

                if (!string.Equals(source, partnerId, StringComparison.Ordinal))
                    return Results.Json(
                        new { code = "FORBIDDEN_RESOURCE", error = "Rezerwacja należy do innego partnera lub nie pochodzi z integracji partnerskiej." },
                        statusCode: StatusCodes.Status403Forbidden
                    );

                if (currentStatus == "cancelled")
                    return Results.Ok(new { id = reservationId, status = "cancelled" });

                if (currentStatus != "confirmed")
                    return Results.Conflict(new { code = "INVALID_STATE", error = "Nie można anulować wizyty, która została już wykonana lub oznaczona jako nieobecność." });

                await using (var cmd = new NpgsqlCommand(
                    "UPDATE reservations SET status = 'cancelled' WHERE id = @id", connection))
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
        });
    }

    private static async Task<IResult?> CheckExistingPartnerReservationAsync(
        NpgsqlConnection connection,
        string partnerId,
        string externalRef,
        CreatePartnerReservationRequest req,
        DateOnly parsedDate,
        TimeOnly parsedTime,
        string customerEmail,
        string? voucherCode)
    {
        var sql = @"
            SELECT
                r.id, r.status, r.service_id, r.employee_id, r.room_id,
                r.reservation_date, r.start_time, r.external_ref, r.source,
                r.voucher_code, c.email
            FROM reservations r
            JOIN clients c ON c.id = r.client_id
            WHERE r.source = @source AND r.external_ref = @externalRef";

        await using var cmd = new NpgsqlCommand(sql, connection);
        cmd.Parameters.AddWithValue("source", partnerId);
        cmd.Parameters.AddWithValue("externalRef", externalRef);

        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return null;

        var existingId = reader.GetGuid(0);
        var existingStatus = reader.GetString(1);
        var existingServiceId = reader.GetInt32(2);
        var existingEmployeeId = reader.GetInt32(3);
        var existingRoomId = reader.GetInt32(4);
        var existingDate = reader.GetFieldValue<DateOnly>(5);
        var existingTime = reader.GetFieldValue<TimeOnly>(6);
        var existingExternalRef = reader.GetString(7);
        var existingSource = reader.GetString(8);
        var existingVoucher = reader.IsDBNull(9) ? null : reader.GetString(9);
        var existingEmail = reader.IsDBNull(10) ? null : reader.GetString(10);

        var samePayload =
            existingServiceId == req.ServiceId &&
            existingDate == parsedDate &&
            existingTime == parsedTime &&
            string.Equals(existingEmail, customerEmail, StringComparison.OrdinalIgnoreCase) &&
            (!req.EmployeeId.HasValue || existingEmployeeId == req.EmployeeId.Value) &&
            (!req.RoomId.HasValue || existingRoomId == req.RoomId.Value) &&
            string.Equals(existingVoucher, voucherCode, StringComparison.Ordinal);

        if (!samePayload)
        {
            return Results.Conflict(new
            {
                code = "EXTERNAL_REF_CONFLICT",
                error = "Podany externalRef został już użyty dla rezerwacji o innej treści."
            });
        }

        return Results.Ok(new
        {
            id = existingId,
            status = existingStatus,
            serviceId = existingServiceId,
            employeeId = existingEmployeeId,
            roomId = existingRoomId,
            date = existingDate.ToString("yyyy-MM-dd"),
            time = existingTime.ToString("HH:mm"),
            externalRef = existingExternalRef,
            source = existingSource
        });
    }

    private static bool TryGetPartnerId(ClaimsPrincipal user, out string partnerId)
    {
        partnerId = user.FindFirst("partnerId")?.Value?.Trim().ToUpperInvariant() ?? string.Empty;
        return AllowedPartners.Contains(partnerId);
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

    private static (string Code, string Error)? ValidateCreatePartnerReservation(
        CreatePartnerReservationRequest req,
        out DateOnly parsedDate,
        out TimeOnly parsedTime,
        out string externalRef,
        out string customerName,
        out string customerEmail,
        out string? customerPhone,
        out string? voucherCode)
    {
        parsedDate = default;
        parsedTime = default;
        externalRef = string.Empty;
        customerName = string.Empty;
        customerEmail = string.Empty;
        customerPhone = null;
        voucherCode = null;

        if (req.ServiceId <= 0)
            return ("VALIDATION_ERROR", "Parametr serviceId musi być większy od zera.");

        if (req.EmployeeId is <= 0)
            return ("VALIDATION_ERROR", "Parametr employeeId musi być większy od zera.");

        if (req.RoomId is <= 0)
            return ("VALIDATION_ERROR", "Parametr roomId musi być większy od zera.");

        if (string.IsNullOrWhiteSpace(req.Date) ||
            !DateOnly.TryParseExact(req.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsedDate))
            return ("VALIDATION_ERROR", "Parametr date musi mieć format RRRR-MM-DD.");

        if (string.IsNullOrWhiteSpace(req.Time) ||
            !TimeOnly.TryParseExact(req.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsedTime) ||
            parsedTime.Minute % 30 != 0)
            return ("VALIDATION_ERROR", "Parametr time musi mieć format HH:MM w siatce co 30 minut.");

        if (parsedDate.ToDateTime(parsedTime) <= DateTime.Now)
            return ("VALIDATION_ERROR", "Termin rezerwacji musi być w przyszłości.");

        externalRef = req.ExternalRef?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(externalRef) || externalRef.Length > 64)
            return ("VALIDATION_ERROR", "Parametr externalRef jest wymagany i może mieć maksymalnie 64 znaki.");

        if (req.Customer is null)
            return ("INVALID_CLIENT", "Dane klienta (customer) są wymagane.");

        customerName = req.Customer.Name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(customerName) || customerName.Length > 100)
            return ("INVALID_CLIENT", "Imię i nazwisko klienta (customer.name) jest wymagane i może mieć maksymalnie 100 znaków.");

        customerEmail = req.Customer.Email?.Trim().ToLowerInvariant() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(customerEmail) || customerEmail.Length > 255 || !EmailRegex.IsMatch(customerEmail))
            return ("INVALID_CLIENT", "Poprawny adres e-mail klienta (customer.email) jest wymagany.");

        if (!string.IsNullOrWhiteSpace(req.Customer.Phone))
        {
            customerPhone = req.Customer.Phone.Trim();
            var digitCount = customerPhone.Count(char.IsDigit);
            if (customerPhone.Length > 30 || !PhoneRegex.IsMatch(customerPhone) || digitCount < 7 || digitCount > 15)
                return ("INVALID_CLIENT", "Podany numer telefonu klienta (customer.phone) jest nieprawidłowy.");
        }

        voucherCode = string.IsNullOrWhiteSpace(req.VoucherCode) ? null : req.VoucherCode.Trim();
        if (voucherCode is not null && voucherCode.Length > 50)
            return ("VALIDATION_ERROR", "Kod vouchera może mieć maksymalnie 50 znaków.");

        return null;
    }
}