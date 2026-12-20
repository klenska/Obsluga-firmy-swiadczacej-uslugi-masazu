using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;
namespace BackEnd.Swagger;

public class DateParameterFilter : IParameterFilter
{
    public void Apply(IOpenApiParameter parameter, ParameterFilterContext context)
    {
        if (parameter is OpenApiParameter param &&
            param.Name == "date" &&
            param.Schema is OpenApiSchema schema)
        {
            schema.Format = "yyyy-MM-dd";
        }
    }
}