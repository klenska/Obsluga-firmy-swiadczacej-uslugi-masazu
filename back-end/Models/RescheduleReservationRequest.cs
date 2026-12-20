using System.ComponentModel.DataAnnotations;
namespace BackEnd.Models;

public record RescheduleReservationRequest(
    [property: Required] string Date,
    [property: Required] string Time,
    int? EmployeeId = null,
    int? RoomId = null
);