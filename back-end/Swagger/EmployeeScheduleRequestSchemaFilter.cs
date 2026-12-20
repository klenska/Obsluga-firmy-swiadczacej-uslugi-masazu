using BackEnd.Models;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;
namespace BackEnd.Swagger;

public class EmployeeScheduleRequestSchemaFilter : ISchemaFilter
{
    public void Apply(IOpenApiSchema schema, SchemaFilterContext context)
    {
        if (context.Type != typeof(EmployeeScheduleRequest) || schema is not OpenApiSchema root || root.Properties is null)
            return;

        if (root.Properties.TryGetValue("from", out var fromProp) && fromProp is OpenApiSchema from)
            from.Format = "HH:mm";

        if (root.Properties.TryGetValue("to", out var toProp) && toProp is OpenApiSchema to)
        {
            to.Format = "HH:mm";
            to.Description = "Późniejsza niż 'from'.";
        }

        if (root.Properties.TryGetValue("breakFrom", out var breakFromProp) && breakFromProp is OpenApiSchema breakFrom)
        {
            breakFrom.Format = "HH:mm";
            breakFrom.Description = "W godzinach pracy.";
        }

        if (root.Properties.TryGetValue("breakTo", out var breakToProp) && breakToProp is OpenApiSchema breakTo)
        {
            breakTo.Format = "HH:mm";
            breakTo.Description = "Późniejsza niż 'breakFrom', w godzinach pracy.";
        }

        if (root.Properties.TryGetValue("days", out var daysProp) && daysProp is OpenApiSchema days)
        {
            days.Description = "0 = niedziela, 1–6 = poniedziałek–sobota.";
            if (days.Items is OpenApiSchema dayItem)
            {
                dayItem.Minimum = "0";
                dayItem.Maximum = "6";
            }
        }

        if (root.Properties.TryGetValue("daysOff", out var offProp) && offProp is OpenApiSchema daysOff)
        {
            if (daysOff.Items is OpenApiSchema offItem)
                offItem.Format = "yyyy-MM-dd";
        }
    }
}