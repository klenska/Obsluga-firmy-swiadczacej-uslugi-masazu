namespace BackEnd.Models;

public record AvailabilitySlot(
    string Time,
    int EmployeeId,
    int RoomId
);

public record AvailabilityResponse(
    int ServiceId,
    string Date,
    AvailabilitySlot[] Slots
);