using System.ComponentModel.DataAnnotations;
namespace BackEnd.Models;

public record CreateClientRequest(
    [property: Required, MaxLength(100)] string Name,
    [property: MaxLength(255)] string? Email = null,
    [property: MaxLength(30)] string? Phone = null
);