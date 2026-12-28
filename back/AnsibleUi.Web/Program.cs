using AnsibleUi.Web.Runner;
using AnsibleUi.Web;
using AnsibleUi.Adapters.MongoDB.Injections;
using AnsibleUi.ServiceDefaults;
using AnsibleUi.Sockets.Hubs;
using AnsibleUi.Sockets.Injections;
using AnsibleUi.Web.Auth;
using AnsibleUi.Web.Filters;
using System.Text.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddLogging(x => x.AddSimpleConsole(l => l.SingleLine = true));

// Environment-specific config: mounted secret in production, gitignored local file in dev.
builder.Configuration.AddJsonFile("appsettings.docker.json", true, true);
builder.Configuration.AddJsonFile("appsettings.Local.json", true, true);

builder.AddServiceDefaults();
builder.Services.AddApiTelemetry();

builder.Services.AddAnsibleUiDb(builder.Configuration);
builder.Services.AddAnsibleUiSockets(builder.Configuration);
builder.Services.AddAnsibleUiRunnerApi(builder.Configuration);
builder.Services.AddAnsibleUiAuth(builder.Configuration);

// Serialize enums (e.g. RunStatus) as their names, not ints, so REST payloads match the
// string values SignalR sends and the frontend compares against (run.status === "Running").
builder.Services.AddControllers(options => options.Filters.Add<HttpExceptionFilter>())
	.AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// CORS — front (dev: localhost:5173; prod: same origin) with credentials (SignalR).
const string corsPolicy = "spa";
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
var origins = allowedOrigins.Append("http://localhost:5173").Distinct().ToArray();
builder.Services.AddCors(options => options.AddPolicy(corsPolicy, policy =>
	policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod().AllowCredentials()));

var app = builder.Build();

// Both slots share an origin. Never reuse the SPA shell or runtime config across slots.
app.Use(async (context, next) =>
{
	if (context.Request.Headers["Canary"] == "true" || context.Request.Path == "/conf.js")
	{
		context.Response.Headers.CacheControl = "private, no-store";
		context.Response.Headers.Append("Vary", "Canary");
	}
	await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();

if (app.Environment.IsDevelopment())
{
	app.UseSwagger();
	app.UseSwaggerUI();
}

app.UseCors(corsPolicy);
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapHub<RunHub>("/hubs/runs").RequireAuthorization();
app.MapDefaultEndpoints(); // /health, /alive

// Tells the operator which version answers: marked requests reach production while no Canary is deployed.
app.MapGet("/api/delivery", (HttpRequest request, IConfiguration config) =>
	new { CanaryRequested = request.Headers["Canary"] == "true", Version = config["APP_VERSION"] }).RequireAuthorization();

// SPA fallback — any non-API/non-hub route serves the React app (wwwroot/index.html).
app.MapFallbackToFile("index.html");

app.Run();
