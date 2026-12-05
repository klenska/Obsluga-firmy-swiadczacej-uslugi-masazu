using System.ComponentModel.DataAnnotations;
namespace BackEnd.Models;

public record EmployeeScheduleRequest(
    [property: Required] string From,
    [property: Required] string To,
    [property: Required] string BreakFrom,
    [property: Required] string BreakTo,
    [property: Required, MinLength(1)] int[] Days,
    [property: Required] string[] DaysOff
);