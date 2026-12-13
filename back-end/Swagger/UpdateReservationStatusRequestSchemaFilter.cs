using BackEnd.Models;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;
namespace BackEnd.Swagger;

public class UpdateReservationStatusRequestSchemaFilter : ISchemaFilter
{
    public void Apply(IOpenApiSchema schema, SchemaFilterContext context)
    {
        if (context.Type != typeof(UpdateReservationStatusRequest) || schema is not OpenApiSchema root || root.Properties is null)
            return;

        if (root.Properties.TryGetValue("status", out var statusProp) && statusProp is OpenApiSchema status)
        {
            status.Description = "Dozwolone wartości: completed, no_show.";
        }
    }
}