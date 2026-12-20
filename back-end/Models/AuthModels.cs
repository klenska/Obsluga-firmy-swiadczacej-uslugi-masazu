using System.ComponentModel.DataAnnotations;
namespace BackEnd.Models;

public record LoginRequest(
    [Required] string Email,
    [Required] string Password
);