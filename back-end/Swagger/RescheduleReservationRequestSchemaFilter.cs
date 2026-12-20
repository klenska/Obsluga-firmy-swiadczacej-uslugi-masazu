using BackEnd.Models;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;
namespace BackEnd.Swagger;

public class RescheduleReservationRequestSchemaFilter : ISchemaFilter
{
    public void Apply(IOpenApiSchema schema, SchemaFilterContext context)
    {
        if (context.Type != typeof(RescheduleReservationRequest) || schema is not OpenApiSchema root || root.Properties is null)
            return;

        if (root.Properties.TryGetValue("date", out var dateProp) && dateProp is OpenApiSchema date)
        {
            date.Format = "yyyy-MM-dd";
            date.Description = "Nie może być datą z przeszłości.";
        }

        if (root.Properties.TryGetValue("time", out var timeProp) && timeProp is OpenApiSchema time)
        {
            time.Format = "HH:mm";
            time.Description = "Godzina w siatce co 30 minut (np. 10:00, 10:30). Termin musi być w przyszłości.";
        }

        if (root.Properties.TryGetValue("employeeId", out var employeeIdProp) && employeeIdProp is OpenApiSchema employeeId)
        {
            employeeId.Minimum = "1";
            employeeId.Description = "Opcjonalny; gdy brak, system wybiera automatycznie.";
        }

        if (root.Properties.TryGetValue("roomId", out var roomIdProp) && roomIdProp is OpenApiSchema roomId)
        {
            roomId.Minimum = "1";
            roomId.Description = "Opcjonalny; gdy brak, system wybiera automatycznie.";
        }
    }
}