using BackEnd.Models;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;
namespace BackEnd.Swagger;

public class CreatePartnerReservationRequestSchemaFilter : ISchemaFilter
{
    public void Apply(IOpenApiSchema schema, SchemaFilterContext context)
    {
        if (schema is not OpenApiSchema root || root.Properties is null)
            return;

        if (context.Type == typeof(CreatePartnerReservationRequest))
        {
            if (root.Properties.TryGetValue("serviceId", out var serviceIdProp) && serviceIdProp is OpenApiSchema serviceId)
                serviceId.Minimum = "1";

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

            if (root.Properties.TryGetValue("externalRef", out var externalRefProp) && externalRefProp is OpenApiSchema externalRef)
            {
                externalRef.MaxLength = 64;
                externalRef.Description = "Unikalny identyfikator rezerwacji po stronie partnera.";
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

            if (context.SchemaRepository.Schemas.TryGetValue(nameof(PartnerCustomerRequest), out var customerSchema))
            {
                root.Properties["customer"] = customerSchema;
                context.SchemaRepository.Schemas.Remove(nameof(PartnerCustomerRequest));
            }
        }
        else if (context.Type == typeof(PartnerCustomerRequest))
        {
            if (root.Properties.TryGetValue("name", out var nameProp) && nameProp is OpenApiSchema name)
            {
                name.MaxLength = 100;
                name.Description = "Imię i nazwisko klienta partnera.";
            }

            if (root.Properties.TryGetValue("email", out var emailProp) && emailProp is OpenApiSchema email)
            {
                email.Format = "email";
                email.MaxLength = 255;
                email.Description = "Wymagany adres e-mail klienta w prawidłowym formacie.";
            }

            if (root.Properties.TryGetValue("phone", out var phoneProp) && phoneProp is OpenApiSchema phone)
            {
                phone.MaxLength = 30;
                phone.Description = "Opcjonalny numer telefonu klienta w prawidłowym formacie.";
            }
        }
    }
}