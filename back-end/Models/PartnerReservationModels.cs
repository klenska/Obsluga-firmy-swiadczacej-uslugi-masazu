using System.ComponentModel.DataAnnotations;
namespace BackEnd.Models;

public record PartnerCustomerRequest(
    [property: Required] string Name,
    [property: Required] string Email,
    string? Phone = null
);

public record CreatePartnerReservationRequest(
    [property: Required] int ServiceId,
    [property: Required] string Date,
    [property: Required] string Time,
    [property: Required] string ExternalRef,
    [property: Required] PartnerCustomerRequest Customer,
    int? EmployeeId = null,
    int? RoomId = null,
    string? VoucherCode = null
);