using System.ComponentModel.DataAnnotations;
namespace BackEnd.Models;

public record CreateReservationRequest(
    [property: Required] int ServiceId,
    [property: Required] string Date,
    [property: Required] string Time,
    int? ClientId = null,
    int? EmployeeId = null,
    int? RoomId = null,
    string? VoucherCode = null
);