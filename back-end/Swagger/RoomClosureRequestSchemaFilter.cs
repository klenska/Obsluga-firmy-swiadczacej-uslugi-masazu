using BackEnd.Models;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;
namespace BackEnd.Swagger;

public class RoomClosureRequestSchemaFilter : ISchemaFilter
{
    public void Apply(IOpenApiSchema schema, SchemaFilterContext context)
    {
        if (context.Type == typeof(RoomClosureRequest) &&
            schema.Properties is not null &&
            schema.Properties.TryGetValue("date", out var prop) &&
            prop is OpenApiSchema date)
        {
            date.Format = "yyyy-MM-dd";
            date.Description = "Nie może być datą z przeszłości.";
        }
    }
}