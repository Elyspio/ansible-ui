using AnsibleUi.Adapters.MongoDB.Injections;
using AnsibleUi.Adapters.Ssh.Injections;
using AnsibleUi.Adapters.Git;
using AnsibleUi.Adapters.Ansible;
using AnsibleUi.Adapters.Forge;
using AnsibleUi.Abstractions;
using AnsibleUi.Core.Injections;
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

builder.Services.AddAnsibleUiDb(builder.Configuration);
builder.Services.AddAnsibleUiCore(builder.Configuration);
builder.Services.AddAnsibleUiSockets(builder.Configuration);
builder.Services.AddAnsibleUiAdapters(builder.Configuration);
builder.Services.AddAnsibleUiGit(builder.Configuration);
builder.Services.AddAnsibleUiAnsible(builder.Configuration);
var repositoryPath = builder.Configuration.GetValue<string>($"{GitRepositoryOptions.SectionName}:Path") ?? "";
builder.Services.AddOptions<AnsibleOptions>()
	.Validate(options => PosixShell.IsContainedIn(options.WorkingDirectory, repositoryPath), "Ansible:WorkingDirectory must be inside GitRepository:Path");
builder.Services.AddAnsibleUiForge(builder.Configuration);
// Brouillons edit only the Ansible directory, and pull requests always target the reference branch.
builder.Services.PostConfigure<DraftWorkspaceOptions>(options => options.AnsibleDirectory = RelativeAnsibleDirectory(
	builder.Configuration.GetValue<string>($"{AnsibleOptions.SectionName}:WorkingDirectory") ?? "", repositoryPath));
builder.Services.PostConfigure<ForgeOptions>(options =>
{
	var url = builder.Configuration.GetValue<string>($"{GitRepositoryOptions.SectionName}:Url") ?? "";
	options.BaseBranch = builder.Configuration.GetValue<string>($"{GitRepositoryOptions.SectionName}:Branch") ?? "";
	if (ForgeOptions.ParseRepository(url) is not { } repository) return;
	if (string.IsNullOrWhiteSpace(options.Owner)) options.Owner = repository.Owner;
	if (string.IsNullOrWhiteSpace(options.Repository)) options.Repository = repository.Repository;
});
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

// SPA fallback — any non-API/non-hub route serves the React app (wwwroot/index.html).
app.MapFallbackToFile("index.html");

app.Run();

static string RelativeAnsibleDirectory(string workingDirectory, string repositoryPath)
{
	if (!PosixShell.IsContainedIn(workingDirectory, repositoryPath)) return "";
	var root = PosixShell.NormalizeAbsolute(repositoryPath).TrimEnd('/');
	return PosixShell.NormalizeAbsolute(workingDirectory)[root.Length..].TrimStart('/');
}
