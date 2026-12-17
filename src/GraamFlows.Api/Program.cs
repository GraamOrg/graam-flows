using System.Text;
using GraamFlows.Api.Json;
using GraamFlows.Api.Logging;
using GraamFlows.Api.Security;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.Logging.Console;
using Microsoft.OpenApi.Models;

var builder = WebApplication.CreateBuilder(args);

// Console logging: one timestamped line per entry (TightConsoleFormatter), and only the engine's own
// lines — each request writes one when it starts and one when it ends. ASP.NET's per-request
// "Request starting / Executing action / Request finished" chatter is dropped below Warning.
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.FormatterName = TightConsoleFormatter.FormatterName)
    .AddConsoleFormatter<TightConsoleFormatter, ConsoleFormatterOptions>();
builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
builder.Logging.AddFilter("System", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);

// Lift the Kestrel request-body cap entirely. The default 30,000,000-byte
// MaxRequestBodySize is an ASP.NET Core wire-size default, NOT an engine limit —
// the engine runs on the same box. Loan-level tapes (every loan sent with its own
// scored curves, no replining) can exceed 30MB; clients gzip the body so the
// compressed wire bytes stay small. See GraamOrg/graam-harmony#1226.
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = null);

// Decompress gzip'd request bodies transparently (clients set Content-Encoding: gzip).
builder.Services.AddRequestDecompression();

// Add services to the container
// A deal whose groups hold other deals nests each trust inside its holder: model validation walks
// the bound request as deep as the JSON reader reads it (MVC's own default stops at 32 levels).
builder.Services.AddControllers(options => options.MaxValidationDepth = ApiJson.MaxDepth)
    .AddJsonOptions(options => ApiJson.Configure(options.JsonSerializerOptions));

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "GraamFlows API", Version = "v1" });
    // With GRAAMFLOWS_API_TOKEN set, Swagger UI's "Authorize" sends it as a bearer token.
    var bearer = new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http, Scheme = "bearer", In = ParameterLocation.Header,
        Description = "The GRAAMFLOWS_API_TOKEN the API was started with.",
        Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
    };
    c.AddSecurityDefinition("Bearer", bearer);
    c.AddSecurityRequirement(new OpenApiSecurityRequirement { { bearer, Array.Empty<string>() } });
});

// CORS: the origins CORS_ALLOWED_ORIGINS lists; with none, every origin in Development only.
builder.Services.AddCors();
builder.Services.AddOptions<CorsOptions>()
    .Configure<IConfiguration, IHostEnvironment>(ApiExposure.ConfigureCors);

var app = builder.Build();

// Waterfall formulas run as C# in this process: refuse to listen beyond loopback with no token.
ApiExposure.EnsureSafeToServe(app.Configuration);

// Configure the HTTP request pipeline
app.UseSwagger();
app.UseSwaggerUI();

app.UseCors();

// With GRAAMFLOWS_API_TOKEN set, every route but /health and /swagger needs it as a bearer token.
app.UseApiToken(app.Configuration);

// Decompress gzip'd request bodies. MUST run BEFORE the snake_case-normalization
// middleware below, which reads the entire body as UTF-8 text — if it ran first it
// would read raw gzip bytes as a string and corrupt the payload. (#1226)
app.UseRequestDecompression();

// Normalize incoming JSON keys: convert snake_case to camelCase so the API
// accepts both "original_balance" and "originalBalance" transparently.
app.Use(async (context, next) =>
{
    if (context.Request.ContentType?.Contains("json") == true
        && context.Request.ContentLength > 0
        && (context.Request.Method == "POST" || context.Request.Method == "PUT"))
    {
        context.Request.EnableBuffering();
        var body = await new StreamReader(context.Request.Body, Encoding.UTF8).ReadToEndAsync();
        context.Request.Body.Position = 0;

        // Only rewrite if the body contains underscores (fast path: skip if already camelCase)
        if (body.Contains('_'))
        {
            var named = context.Request.Path.StartsWithSegments("/api/revolving")
                ? RevolvingNamedFields
                : ApiJson.NameKeyedFields;
            var normalized = ApiJson.NormalizeKeys(body, named);
            var bytes = Encoding.UTF8.GetBytes(normalized);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
        }
    }

    await next();
});

app.MapControllers();

// Health check endpoint
app.MapGet("/health", () => Results.Ok(new { status = "healthy", timestamp = DateTime.UtcNow }));

var port = Environment.GetEnvironmentVariable("PORT") ?? "5200";
var bindAddress = ApiExposure.BindAddress(app.Configuration);
app.Run($"http://{(bindAddress.Contains(':') && !bindAddress.StartsWith('[') ? $"[{bindAddress}]" : bindAddress)}:{port}");

public partial class Program
{
    /// <summary>Fields of a revolving request keyed by a fee's, a test's or a class's own name.</summary>
    private static readonly IReadOnlySet<string> RevolvingNamedFields = new HashSet<string>
    {
        "feesDue", "triggerState", "usage", "requiredSubordination"
    };
}
