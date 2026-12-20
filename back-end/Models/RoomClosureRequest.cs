using System.ComponentModel.DataAnnotations;
namespace BackEnd.Models;

public record RoomClosureRequest(
    [property: Required] string Date
);