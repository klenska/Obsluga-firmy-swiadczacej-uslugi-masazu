using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using BackEnd.Endpoints;
using BackEnd.Swagger;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SupportNonNullableReferenceTypes();
    options.SchemaFilter<ServiceRequestSchemaFilter>();
    options.SchemaFilter<EmployeeScheduleRequestSchemaFilter>();
    options.SchemaFilter<RoomClosureRequestSchemaFilter>();
    options.ParameterFilter<DateParameterFilter>();
    options.ParameterFilter<RequiredParameterFilter>();
    options.SchemaFilter<CreateReservationRequestSchemaFilter>();
    options.SchemaFilter<RescheduleReservationRequestSchemaFilter>();
    options.SchemaFilter<UpdateReservationStatusRequestSchemaFilter>();
    options.ParameterFilter<ReservationsParameterFilter>();
    options.SchemaFilter<CreateClientRequestSchemaFilter>();
    options.ParameterFilter<ReportsParameterFilter>();
});

// limit żądań (429 TOO_MANY_REQUESTS)
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, token) =>
    {
        context.HttpContext.Response.Headers.RetryAfter = "60";
        context.HttpContext.Response.ContentType = "application/json";
        await context.HttpContext.Response.WriteAsJsonAsync(new
        {
            code = "TOO_MANY_REQUESTS",
            error = "Przekroczono limit żądań. Spróbuj ponownie za chwilę."
        }, token);
    };

    options.AddPolicy("public-get", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 60,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
});

var app = builder.Build();
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}
app.UseRateLimiter();

// obsługa niepoprawnej składni JSON lub błędnego typu pola w body (400 INVALID_JSON)
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (BadHttpRequestException)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(new
        {
            code = "INVALID_JSON",
            error = "Niepoprawna składnia JSON lub niezgodny typ pola w ciele żądania."
        });
    }
});



app.MapGet("/", () => "Serwer Masu Masu SPA działa.").ExcludeFromDescription();

app.MapServicesEndpoints();
app.MapEmployeesEndpoints();
app.MapRoomsEndpoints();
app.MapAvailabilityEndpoints();
app.MapReservationsEndpoints();
app.MapClientsEndpoints();
app.MapReportsEndpoints();

app.Run();





