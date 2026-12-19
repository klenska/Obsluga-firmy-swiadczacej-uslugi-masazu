using BackEnd.Models;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;
namespace BackEnd.Swagger;

public class CreateReservationRequestSchemaFilter : ISchemaFilter
{
    public void Apply(IOpenApiSchema schema, SchemaFilterContext context)
    {
        if (context.Type != typeof(CreateReservationRequest) || schema is not OpenApiSchema root || root.Properties is null)
            return;

        if (root.Properties.TryGetValue("serviceId", out var serviceIdProp) && serviceIdProp is OpenApiSchema serviceId)
            serviceId.Minimum = "1";

        if (root.Properties.TryGetValue("clientId", out var clientIdProp) && clientIdProp is OpenApiSchema clientId)
        {
            clientId.Minimum = "1";
            clientId.Description = "Wymagany dla roli reception. Dla roli client opcjonalny - pobierany z tokenu (nie można wskazać innego klienta).";
        }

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

        if (root.Properties.TryGetValue("voucherCode", out var voucherProp) && voucherProp is OpenApiSchema voucher)
        {
            voucher.MaxLength = 50;
        }
    }
}