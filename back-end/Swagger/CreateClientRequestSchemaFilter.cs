using BackEnd.Models;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;
namespace BackEnd.Swagger;

public class CreateClientRequestSchemaFilter : ISchemaFilter
{
    public void Apply(IOpenApiSchema schema, SchemaFilterContext context)
    {
        if (context.Type != typeof(CreateClientRequest) || schema is not OpenApiSchema root || root.Properties is null)
            return;

        if (root.Properties.TryGetValue("email", out var emailProp) && emailProp is OpenApiSchema email)
        {
            email.Format = "email";
            email.Description = "Opcjonalny, ale należy podać przynajmniej jedno z dwóch: adres e-mail lub numer telefonu. Musi być w prawidłowym formacie.";
        }

        if (root.Properties.TryGetValue("phone", out var phoneProp) && phoneProp is OpenApiSchema phone)
        {
            phone.Description = "Opcjonalny, ale należy podać przynajmniej jedno z dwóch: adres e-mail lub numer telefonu. Musi być w prawidłowym formacie.";
        }
    }
}