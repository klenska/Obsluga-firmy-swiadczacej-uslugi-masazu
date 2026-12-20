using System.ComponentModel.DataAnnotations;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;
namespace BackEnd.Swagger;

public class RequiredParameterFilter : IParameterFilter
{
    public void Apply(IOpenApiParameter parameter, ParameterFilterContext context)
    {
        if (parameter is not OpenApiParameter openApiParam)
            return;

        var isRequired =
            context.ParameterInfo?.IsDefined(typeof(RequiredAttribute), inherit: true) == true ||
            context.PropertyInfo?.IsDefined(typeof(RequiredAttribute), inherit: true) == true;

        if (isRequired)
            openApiParam.Required = true;
    }
}