// Aspire AppHost — orchestrates MongoDB + Redis + Keycloak + the .NET API + the Vite front (dev).

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

var builder = DistributedApplication.CreateBuilder(args);

builder.Services.AddLogging(x => x.AddSimpleConsole(l => l.SingleLine = true));

var isE2E = string.Equals(builder.Configuration["E2E"], "true", StringComparison.OrdinalIgnoreCase);

var mongo = builder.AddMongoDB("mongo");
if (!isE2E) mongo.WithDataVolume();
var mongodb = mongo.AddDatabase("ansible-ui");

// SignalR backplane between API replicas. `aspire run -- --ApiReplicas 2` exercises the multi-replica path.
var redis = builder.AddRedis("redis");
var apiReplicas = builder.Configuration.GetValue("ApiReplicas", 1);

// Keycloak (local identity provider). Realm/client/dev-user seeded from ./realms on first run.
// Port pinned so the issuer URL is stable and identical for both the browser and the API.
var keycloak = builder.AddKeycloak("keycloak", 8080);
if (!isE2E) keycloak.WithDataVolume();
keycloak.WithRealmImport("./Realms");

// Same host-mapped URL the browser and the API both use, so token issuer/audience line up.
var authority = ReferenceExpression.Create($"{keycloak.GetEndpoint("http")}/realms/ansible-ui");
const string clientId = "ansible-ui";

// .NET API — receives the Mongo connection under the "MongoDB" key expected by the app,
// plus OIDC bearer validation pointed at the local Keycloak realm.
var api = builder.AddDotnetProject("api", "../AnsibleUi.Web/AnsibleUi.Web.csproj")
	.WithReference(mongodb, "MongoDB")
	.WithReference(redis, "Redis")
	.WithReplicas(apiReplicas)
	.WaitFor(mongodb)
	.WaitFor(redis)
	.WaitFor(keycloak)
	.WithEnvironment("Auth__Authority", authority)
	.WithEnvironment("Auth__Audience", clientId);

// Keep local development credentials outside the checkout and the Aspire dashboard.
var trust = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ansible-ui", "dev");
if (OperatingSystem.IsWindows()) Directory.CreateDirectory(trust);
else Directory.CreateDirectory(trust, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
var pem = Path.Combine(trust, "sign.pem");
var token = Path.Combine(trust, "token");
if (!File.Exists(pem))
{
	using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
	File.WriteAllText(pem, key.ExportPkcs8PrivateKeyPem());
	File.WriteAllText(Path.Combine(trust, "public.pem"), key.ExportSubjectPublicKeyInfoPem());
}
if (!File.Exists(token)) File.WriteAllText(token, Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
api.WithEnvironment("Runner__Audience", "local-dev")
	.WithEnvironment("Runner__SigningKeyPath", pem)
	.WithEnvironment("Runner__TokenSha256", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(token))))
	.WithEnvironment("Runner__Subject", "9901bdf4-5c0e-41c5-918f-59a362a05173");

// Vite front (Vite+). In dev the Vite proxy routes /api and /hubs to the API.
// The endpoint is pinned on 5173 and un-proxied: stable OIDC origin + working HMR websocket.
// VITE_OIDC_* enable Keycloak login without editing public/conf.js.
builder.AddViteApp("front", "../../front")
	.WithPnpm()
	.WithReference(api)
	.WithEnvironment("VITE_API_TARGET", api.GetEndpoint("https"))
	.WithEnvironment("VITE_OIDC_AUTHORITY", authority)
	.WithEnvironment("VITE_OIDC_CLIENT_ID", clientId)
	.WithEndpoint("http", endpoint =>
	{
		endpoint.Port = 5173;
		endpoint.TargetPort = 5173;
		endpoint.IsProxied = false;
	})
	.WaitFor(api);

builder.Build().Run();
