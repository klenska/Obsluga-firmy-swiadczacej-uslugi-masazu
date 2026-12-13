using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;
namespace BackEnd.Swagger;

public class ReservationsParameterFilter : IParameterFilter
{
    public void Apply(IOpenApiParameter parameter, ParameterFilterContext context)
    {
        if (parameter is not OpenApiParameter param || param.Schema is not OpenApiSchema schema)
            return;

        if (param.Name == "status")
        {
            param.Description = "Dozwolone wartości: confirmed, completed, cancelled, no_show.";
        }
        else if (param.Name == "clientId")
        {
            schema.Minimum = "1";
        }
    }
}