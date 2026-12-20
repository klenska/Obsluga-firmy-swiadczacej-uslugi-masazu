using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;
namespace BackEnd.Swagger;

public class ReportsParameterFilter : IParameterFilter
{
    public void Apply(IOpenApiParameter parameter, ParameterFilterContext context)
    {
        if (parameter is not OpenApiParameter param || param.Schema is not OpenApiSchema schema)
            return;

        if (param.Name == "from")
        {
            schema.Format = "yyyy-MM-dd";
        }
        else if (param.Name == "to")
        {
            schema.Format = "yyyy-MM-dd";
            param.Description = "Nie wcześniej niż 'from'.";
        }
    }
}