using BackEnd.Models;
using Npgsql;
using System.Globalization;
using System.ComponentModel.DataAnnotations;
namespace BackEnd.Endpoints;

public static class AvailabilityEndpoints
{
    public static void MapAvailabilityEndpoints(this WebApplication app)
    {
        var connectionString = app.Configuration.GetConnectionString("DefaultConnection");
        var group = app.MapGroup("/api/availability").WithTags("Availability");

        // ZP-04 GET /api/availability - endpoint do pobierania wolnych terminów

        group.MapGet("", async ([Required] int? serviceId,[Required] string? date, int? employeeId, int? roomId) =>
        {
            // walidacja parametrów query (serviceId, date)
            if (serviceId is null || serviceId <= 0)
                return Results.BadRequest(new { code = "VALIDATION_ERROR", error = "Parametr serviceId jest wymagany." });

            if (string.IsNullOrWhiteSpace(date) ||
                !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate) ||
                parsedDate < DateOnly.FromDateTime(DateTime.Now))
            {
                return Results.BadRequest(new
                {
                    code = "VALIDATION_ERROR",
                    error = "Parametr date musi mieć format RRRR-MM-DD i nie może być z przeszłości."
                });
            }

            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();

                // pobranie czasu trwania usługi oraz przypisanych masażystów i gabinetów
                var serviceSql = @"
                    SELECT
                        s.duration_minutes,
                        COALESCE((SELECT array_agg(employee_id) FROM service_employees WHERE service_id = s.id), '{}') AS therapists,
                        COALESCE((SELECT array_agg(room_id) FROM service_rooms WHERE service_id = s.id), '{}') AS rooms
                    FROM services s
                    WHERE s.id = @serviceId";

                int durationMinutes;
                int[] allowedEmployees;
                int[] allowedRooms;

                await using (var cmd = new NpgsqlCommand(serviceSql, connection))
                {
                    cmd.Parameters.AddWithValue("serviceId", serviceId.Value);
                    await using var reader = await cmd.ExecuteReaderAsync();

                    if (!await reader.ReadAsync())
                    {
                        return Results.NotFound(new
                        {
                            code = "SERVICE_NOT_FOUND",
                            error = "Usługa o podanym identyfikatorze nie istnieje."
                        });
                    }

                    durationMinutes = reader.GetInt32(0);
                    allowedEmployees = reader.GetFieldValue<int[]>(1);
                    allowedRooms = reader.GetFieldValue<int[]>(2);
                }

                // opcjonalne zawężenie do jednego masażysty / gabinetu
                if (employeeId.HasValue)
                {
                    if (!allowedEmployees.Contains(employeeId.Value))
                        return Results.BadRequest(new { code = "VALIDATION_ERROR", error = "Wybrany masażysta nie wykonuje tej usługi." });

                    allowedEmployees = new[] { employeeId.Value };
                }

                if (roomId.HasValue)
                {
                    if (!allowedRooms.Contains(roomId.Value))
                        return Results.BadRequest(new { code = "VALIDATION_ERROR", error = "Wybrany gabinet nie obsługuje tej usługi." });

                    allowedRooms = new[] { roomId.Value };
                }

                //---- pobranie grafików masażystów, wyłączeń gabinetów i rezerwacji z tego dnia
                
                if (allowedEmployees.Length == 0 || allowedRooms.Length == 0)
                    return Results.Ok(new AvailabilityResponse(serviceId.Value, date, Array.Empty<AvailabilitySlot>()));

                // odsianie gabinetów zamkniętych w tym dniu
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

                var availableRooms = allowedRooms
                    .Where(r => !closedRooms.Contains(r))
                    .OrderBy(r => r)
                    .ToList();

                if (availableRooms.Count == 0)
                    return Results.Ok(new AvailabilityResponse(serviceId.Value, date, Array.Empty<AvailabilitySlot>()));

                // pobranie masażystów, którzy pracują w ten dzień tygodnia i nie mają dnia wolnego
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

                if (workingEmployees.Count == 0)
                    return Results.Ok(new AvailabilityResponse(serviceId.Value, date, Array.Empty<AvailabilitySlot>()));

                // pobranie wszystkich aktywnych rezerwacji z tego dnia (poza cancelled)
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
                // ---- wyznaczenie wolnych slotów (co 30 min, z równomiernym rozkładem obciążenia)

                // Policzenie łącznego czasu pracy (w minutach) każdego masażysty w tym dniu
                var employeeLoad = reservations
                    .GroupBy(r => r.EmployeeId)
                    .ToDictionary(g => g.Key, g => g.Sum(r => r.EndMin - r.StartMin));

                // Sortowanie: najpierw najmniej obciążony w tym dniu, przy remisie po id
                var sortedEmployees = workingEmployees
                    .OrderBy(e => employeeLoad.GetValueOrDefault(e.Id, 0))
                    .ThenBy(e => e.Id)
                    .ToList();

                const int slotStepMinutes = 30;
                var minStart = sortedEmployees.Min(e => e.ShiftStartMin);
                var maxEnd = sortedEmployees.Max(e => e.ShiftEndMin);

                // Wyrównanie startu pętli do pełnych 30 minut (np. 09:00, 09:30)
                var firstSlot = minStart % slotStepMinutes == 0
                    ? minStart
                    : minStart + (slotStepMinutes - minStart % slotStepMinutes);

                var now = DateTime.Now;
                var slots = new List<AvailabilitySlot>();

                for (var slotStart = firstSlot; slotStart + durationMinutes <= maxEnd; slotStart += slotStepMinutes)
                {
                    var slotEnd = slotStart + durationMinutes;

                    // Pominięcie godzin z przeszłości (istotne, gdy date == dzisiaj)
                    var slotDateTime = parsedDate.ToDateTime(new TimeOnly(slotStart / 60, slotStart % 60));
                    if (slotDateTime <= now)
                        continue;

                    // Znalezienie pierwszego wolnego masażysty (z posortowanej listy najmniej obciążonych)
                    var freeEmployee = sortedEmployees.FirstOrDefault(emp =>
                        slotStart >= emp.ShiftStartMin &&
                        slotEnd <= emp.ShiftEndMin &&
                        !(emp.BreakStartMin.HasValue && emp.BreakEndMin.HasValue &&
                        Overlaps(slotStart, slotEnd, emp.BreakStartMin.Value, emp.BreakEndMin.Value)) &&
                        !reservations.Any(r => r.EmployeeId == emp.Id && Overlaps(slotStart, slotEnd, r.StartMin, r.EndMin))
                    );

                    if (freeEmployee is null)
                        continue;

                    // Znalezienie pierwszego wolnego gabinetu
                    var freeRoom = availableRooms.FirstOrDefault(room =>
                        !reservations.Any(r => r.RoomId == room && Overlaps(slotStart, slotEnd, r.StartMin, r.EndMin))
                    );

                    if (freeRoom == 0)
                        continue;

                    var timeLabel = $"{slotStart / 60:D2}:{slotStart % 60:D2}";
                    slots.Add(new AvailabilitySlot(timeLabel, freeEmployee.Id, freeRoom));
                }

                return Results.Ok(new AvailabilityResponse(serviceId.Value, date, slots.ToArray()));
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
    }
    // pomocnicze metody i rekordy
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
}