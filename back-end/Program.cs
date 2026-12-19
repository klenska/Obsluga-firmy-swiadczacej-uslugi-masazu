using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using BackEnd.Endpoints;
using BackEnd.Swagger;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using BackEnd.Auth;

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
    options.SchemaFilter<CreatePartnerReservationRequestSchemaFilter>();
    // przycisk "Authorize" (Bearer JWT) w Swagger UI
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Wklej sam token JWT z POST /api/auth/login (bez słowa Bearer)."
    });

    options.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        [new OpenApiSecuritySchemeReference("Bearer", document)] = []
    });
});

// konfiguracja uwierzytelniania JWT
var jwtSection = builder.Configuration.GetSection("Jwt");
var jwtSecret = jwtSection["Secret"] ?? throw new InvalidOperationException("Brak konfiguracji Jwt:Secret.");
var jwtIssuer = jwtSection["Issuer"] ?? "MasuMasuSPA";
var jwtAudience = jwtSection["Audience"] ?? "MasuMasuSPA.Api";

builder.Services.AddSingleton<JwtTokenService>();

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        // zachowanie oryginalnych nazw claimów z tokenu (sub, role, scope, partnerId)
        options.MapInboundClaims = false;

        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtIssuer,
            ValidateAudience = true,
            ValidAudience = jwtAudience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret)),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero,
            NameClaimType = "sub",
            RoleClaimType = "role"
        };

        options.Events = new JwtBearerEvents
        {
            OnAuthenticationFailed = context =>
            {
                context.HttpContext.Items["AuthError"] = context.Exception is SecurityTokenExpiredException
                    ? "Token wygasł."
                    : "Token jest nieprawidłowy.";
                return Task.CompletedTask;
            },
            OnChallenge = async context =>
            {
                context.HandleResponse();
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = "Bearer";
                context.Response.ContentType = "application/json";

                var errorMessage = context.HttpContext.Items["AuthError"] as string
                    ?? "Wymagane uwierzytelnienie. Podaj ważny token Bearer.";

                await context.Response.WriteAsJsonAsync(new
                {
                    code = "UNAUTHENTICATED",
                    error = errorMessage
                });
            },
            OnForbidden = async context =>
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                context.Response.ContentType = "application/json";

                var isInternal = context.Request.Path.StartsWithSegments("/internal");
                await context.Response.WriteAsJsonAsync(new
                {
                    code = isInternal ? "INSUFFICIENT_SCOPE" : "FORBIDDEN_ROLE",
                    error = isInternal
                        ? "Token nie posiada wymaganego zakresu uprawnień."
                        : "Brak uprawnień do wykonania tej operacji."
                });
            }
        };
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("ReceptionOnly", policy => policy.RequireRole("reception"));
    options.AddPolicy("OwnerOnly", policy => policy.RequireRole("owner"));
    options.AddPolicy("ReceptionOrOwner", policy => policy.RequireRole("reception", "owner"));
    options.AddPolicy("ClientOrReception", policy => policy.RequireRole("client", "reception"));
    options.AddPolicy("ClientReceptionOrOwner", policy => policy.RequireRole("client", "reception", "owner"));
    options.AddPolicy("PartnerOnly", policy => policy.RequireRole("partner"));
    options.AddPolicy("HealthReadScope", policy =>
        policy.RequireAssertion(context =>
            context.User.FindAll("scope")
                .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Contains("health:read")));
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
    options.AddPolicy("auth-login", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
});

// CORS dla aplikacji przeglądarkowej
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(options =>
{
    options.AddPolicy("Frontend", policy =>
        policy.WithOrigins(allowedOrigins)
              .WithMethods("GET", "POST", "PUT", "PATCH", "DELETE")
              .WithHeaders("Authorization", "Content-Type")
              .WithExposedHeaders("Location"));
});

var app = builder.Build();
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}
app.UseCors("Frontend");
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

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
app.MapAuthEndpoints();
app.MapPartnerReservationsEndpoints();
app.MapInternalEndpoints();

app.Run();





