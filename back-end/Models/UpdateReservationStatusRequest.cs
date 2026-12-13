using System.ComponentModel.DataAnnotations;
namespace BackEnd.Models;

public record UpdateReservationStatusRequest(
    [property: Required] string Status
);