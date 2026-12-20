using BackEnd.Models;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;
namespace BackEnd.Swagger;

public class ServiceRequestSchemaFilter : ISchemaFilter
{
    public void Apply(IOpenApiSchema schema, SchemaFilterContext context)
    {
        if (context.Type == typeof(ServiceRequest) &&
            schema.Properties is not null &&
            schema.Properties.TryGetValue("duration", out var prop) &&
            prop is OpenApiSchema duration)
        {
            duration.MultipleOf = 15;
            duration.Description = "Czas trwania w minutach (wielokrotność 15).";
        }
    }
}