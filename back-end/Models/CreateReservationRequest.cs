using System.ComponentModel.DataAnnotations;
namespace BackEnd.Models;

public record CreateReservationRequest(
    [property: Required] int ServiceId,
    [property: Required] int ClientId,
    [property: Required] string Date,
    [property: Required] string Time,
    int? EmployeeId = null,
    int? RoomId = null,
    string? VoucherCode = null
);