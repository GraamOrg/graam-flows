using System.Text;
using GraamFlows.Api.Json;
using GraamFlows.Api.Logging;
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
});

// Add CORS for local development
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.AllowAnyOrigin()
            .AllowAnyMethod()
            .AllowAnyHeader();
    });
});

var app = builder.Build();

// Configure the HTTP request pipeline
app.UseSwagger();
app.UseSwaggerUI();

app.UseCors();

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
app.Run($"http://0.0.0.0:{port}");

public partial class Program
{
    /// <summary>Fields of a revolving request keyed by a fee's, a test's or a class's own name.</summary>
    private static readonly IReadOnlySet<string> RevolvingNamedFields = new HashSet<string>
    {
        "feesDue", "triggerState", "usage", "requiredSubordination"
    };
}
