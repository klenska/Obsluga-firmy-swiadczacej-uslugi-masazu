using System.ComponentModel.DataAnnotations;
namespace BackEnd.Models;

public record ServiceRequest(
    [property: Required, MaxLength(100)] string Name,
    [property: Required, Range(15, 240)] int Duration,
    [property: Required, Range(0, double.MaxValue)] decimal Price,
    string? Description,
    [property: Required, MinLength(1)] int[] Therapists,
    [property: Required, MinLength(1)] int[] Rooms
);