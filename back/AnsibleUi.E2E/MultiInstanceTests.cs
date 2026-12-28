using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using AnsibleUi.Abstractions.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AnsibleUi.E2E;

/// <summary>
///     Two real API processes on the same MongoDB and Redis. The test plays the worker, which may reach
///     either instance on each request, and a browser connected to only one of them.
/// </summary>
public sealed class MultiInstanceTests(MultiInstanceTests.Cluster cluster) : IClassFixture<MultiInstanceTests.Cluster>
{
	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

	[Fact]
	public async Task Scheduled_endpoint_requires_worker_and_deduplicates_between_replicas()
	{
		var ct = TestContext.Current.CancellationToken;
		var database = $"schedule-{Guid.NewGuid():N}";
		await using var first = await cluster.StartAsync(database, ct);
		await using var second = await cluster.StartAsync(database, ct);
		var now = DateTimeOffset.UtcNow;
		var p = new ScheduleProfile { Id = "audit", Playbook = "playbooks/site.yml",
			OffsetMinutes = now.Minute };
		var publication = new Publication(new(new string('a', 40), [Playbook.FromPath(p.Playbook)], new([], [])), []);
		using var published = await first.Worker.PostAsJsonAsync("/api/runner/publish", publication, ct);
		published.EnsureSuccessStatusCode();
		var request = new ScheduleRequest(p, p.RunId("test", p.Slot(now)));
		const string url = "/api/runner/scheduled";
		(await first.Worker.PostAsJsonAsync(url, request, ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
		var editing = new ScheduleEditing("test", [p.Playbook], [""], "ansible.example.org", ["credential"]);
		(await first.User.PostAsJsonAsync("/api/runner/schedules", new ScheduleState(1, [p], editing), ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
		(await first.Worker.PostAsJsonAsync("/api/runner/schedules", new ScheduleState(1, [p], editing), ct)).EnsureSuccessStatusCode();
		(await first.User.PostAsJsonAsync(url, request, ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
		(await first.Worker.GetAsync("/api/schedules", ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
		(await first.Worker.PostAsJsonAsync(url, request, ct)).EnsureSuccessStatusCode();
		(await second.Worker.PostAsJsonAsync(url, request, ct)).EnsureSuccessStatusCode();
		var runs = await second.User.GetFromJsonAsync<Run[]>("/api/runs", Json, ct);
		runs!.Single().ScheduleId.ShouldBe(p.Id);
		(await AcquireAsync(first, ct)).Id.ShouldBe(request.RunId);

		var change = new SignedScheduleChange("content", new("challenge", "credential", "client", "authenticator", "signature"));
		(await first.Worker.PostAsJsonAsync("/api/schedules/changes", change, ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
		(await first.User.PostAsJsonAsync("/api/schedules/changes", change, ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
		using var poll = await second.Worker.PostAsync("/api/runner/acquire", null, ct);
		poll.Headers.Contains("X-Schedule-Change").ShouldBeTrue();
		using var taken = await second.Worker.PostAsync("/api/runner/schedule-change", null, ct);
		(await taken.Content.ReadFromJsonAsync<SignedScheduleChange>(ct)).ShouldBe(change);
	}

	[Fact]
	public async Task Delivery_tells_which_version_answers_a_marked_request()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var api = await cluster.StartAsync($"delivery-{Guid.NewGuid():N}", ct);
		const string url = "/api/delivery";
		(await api.Worker.GetAsync(url, ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
		(await api.User.GetStringAsync(url, ct)).ShouldBe("""{"canaryRequested":false,"version":"main-test"}""");
		api.User.DefaultRequestHeaders.Add("Canary", "true");
		(await api.User.GetStringAsync(url, ct)).ShouldBe("""{"canaryRequested":true,"version":"main-test"}""");
	}

	[Fact]
	public async Task Run_continues_on_the_other_instance_after_a_crash()
	{
		var ct = TestContext.Current.CancellationToken;
		var database = $"crash-{Guid.NewGuid():N}";
		await using var first = await cluster.StartAsync(database, ct);
		await using var second = await cluster.StartAsync(database, ct);
		await PublishAsync(first, ct);
		await using var browser = await Browser.ConnectAsync(second, ct);
		var run = await SubmitAsync(second, ct);
		await browser.Hub.InvokeAsync("WatchRun", run.Id, ct);

		// The first instance dies with the answer of a reservation, then with the answer of a progress report.
		var lost = await AcquireAsync(first, ct);
		var job = await AcquireAsync(second, ct);
		job.Attempt.ShouldBe(lost.Attempt);
		(await ReportAsync(first, new(run.Id, job.Attempt, 0, Start: true), ct)).Started.ShouldBeTrue();
		var line = new Progress(run.Id, job.Attempt, 0, "one\n");
		(await ReportAsync(first, line, ct)).Next.ShouldBe(1);
		(await browser.NextOutputAsync(ct)).ShouldBe("one\n");
		first.Kill();

		(await ReportAsync(second, line, ct)).Next.ShouldBe(1);
		(await ReportAsync(second, line with { Sequence = 1, Output = "two\n" }, ct)).Next.ShouldBe(2);
		(await browser.NextOutputAsync(ct)).ShouldBe("two\n");
		(await second.User.PostAsync($"/api/runs/{run.Id}/cancel", null, ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
		(await ReportAsync(second, new(run.Id, job.Attempt, 2), ct)).Cancel.ShouldBeTrue();
		(await ReportAsync(second, new(run.Id, job.Attempt, 2, ExitCode: -2), ct)).Finished.ShouldBeTrue();
		var stored = (await second.User.GetFromJsonAsync<Run>($"/api/runs/{run.Id}", Json, ct))!;
		stored.Status.ShouldBe(RunStatus.Canceled);
		string.Concat(stored.Output).ShouldBe("one\ntwo\n");

		var next = await SubmitAsync(second, ct);
		(await AcquireAsync(second, ct)).Id.ShouldBe(next.Id);
	}

	[Fact]
	public async Task Submission_repeated_on_the_other_instance_queues_a_single_run()
	{
		var ct = TestContext.Current.CancellationToken;
		var database = $"submit-{Guid.NewGuid():N}";
		await using var first = await cluster.StartAsync(database, ct);
		await using var second = await cluster.StartAsync(database, ct);
		await PublishAsync(first, ct);
		var id = Guid.NewGuid();
		var request = new { id, playbook = "playbooks/site.yml", check = true };
		async Task<HttpStatusCode> SubmitToAsync(Instance api, HttpContent body)
		{
			using var response = await api.User.PostAsync("/api/runs", body, ct);
			if (response.IsSuccessStatusCode) (await response.Content.ReadFromJsonAsync<Run>(Json, ct))!.Id.ShouldBe(id);
			return response.StatusCode;
		}

		var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => SubmitToAsync(i % 2 == 0 ? first : second, JsonContent.Create(request))));
		answers.ShouldAllBe(status => status == HttpStatusCode.Created);
		first.Kill();
		(await SubmitToAsync(second, JsonContent.Create(request))).ShouldBe(HttpStatusCode.Created);
		// The answer does not depend on the publication, which can wait for an approval by then.
		using (var pending = await second.Worker.PostAsync("/api/runner/unapproved", null, ct)) pending.EnsureSuccessStatusCode();
		(await SubmitToAsync(second, JsonContent.Create(request))).ShouldBe(HttpStatusCode.Created);
		(await SubmitToAsync(second, JsonContent.Create(new { id, playbook = "playbooks/site.yml" }))).ShouldBe(HttpStatusCode.Conflict);
		(await SubmitToAsync(second, JsonContent.Create(new { id = Guid.Empty, playbook = "playbooks/site.yml" }))).ShouldBe(HttpStatusCode.BadRequest);
		(await SubmitToAsync(second, JsonContent.Create(new { id = Guid.NewGuid(), playbook = "playbooks/site.yml" }))).ShouldBe(HttpStatusCode.Conflict);
		(await second.User.GetFromJsonAsync<Run[]>("/api/runs", Json, ct))!.ShouldHaveSingleItem().Id.ShouldBe(id);
	}

	[Fact]
	public async Task Losing_redis_only_degrades_realtime()
	{
		var ct = TestContext.Current.CancellationToken;
		var database = $"redis-{Guid.NewGuid():N}";
		await using var api = await cluster.StartAsync(database, ct);
		await PublishAsync(api, ct);
		await using var browser = await Browser.ConnectAsync(api, ct);
		Instance late;
		await cluster.Redis.PauseAsync(ct);
		try
		{
			var elapsed = Stopwatch.StartNew();
			var run = await SubmitAsync(api, ct);
			var job = await AcquireAsync(api, ct);
			(await ReportAsync(api, new(run.Id, job.Attempt, 0, Start: true), ct)).Started.ShouldBeTrue();
			for (var i = 0; i < 3; i++)
				(await ReportAsync(api, new(run.Id, job.Attempt, i, "line\n"), ct)).Next.ShouldBe(i + 1);
			(await ReportAsync(api, new(run.Id, job.Attempt, 3, ExitCode: 0), ct)).Finished.ShouldBeTrue();
			(await api.User.GetAsync("/health", ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
			elapsed.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
			// An instance can also start during the outage.
			late = await cluster.StartAsync(database, ct);
			elapsed.Restart();
			await SubmitAsync(late, ct);
			elapsed.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
			// Its first browser fails to join, which must not leave the instance deaf afterwards.
			await Record.ExceptionAsync(async () =>
			{
				await using var early = await Browser.ConnectAsync(late, ct);
				await early.Hub.InvokeAsync("WatchRun", run.Id, ct);
			});
		}
		finally { await cluster.Redis.UnpauseAsync(CancellationToken.None); }

		// Realtime comes back by itself, from one instance to the other.
		await using var _ = late;
		var next = await AcquireAsync(api, ct);
		var recovery = Stopwatch.StartNew();
		await using var other = await ReconnectAsync();
		await other.Hub.InvokeAsync("WatchRun", next.Id, ct);
		var output = other.NextOutputAsync(ct, TimeSpan.FromSeconds(40));
		for (var i = 0; !output.IsCompleted; i++)
		{
			await ReportAsync(api, new(next.Id, next.Attempt, i, "back\n"), ct);
			await Task.Delay(500, ct);
		}
		(await output).ShouldBe("back\n");
		var submitted = await SubmitAsync(api, ct);
		(await other.NextChangeAsync(submitted.Id, ct)).ShouldBe("Queued");

		async Task<Browser> ReconnectAsync()
		{
			while (true)
			{
				try { return await Browser.ConnectAsync(late, ct); }
				catch (Exception e) when (e is not OperationCanceledException && recovery.Elapsed < TimeSpan.FromSeconds(40))
				{
					await Task.Delay(500, ct);
				}
			}
		}
	}

	private static async Task PublishAsync(Instance api, CancellationToken ct)
	{
		var publication = new Publication(new("revision", [Playbook.FromPath("playbooks/site.yml")], new([], [])), []);
		using var response = await api.Worker.PostAsJsonAsync("/api/runner/publish", publication, ct);
		response.EnsureSuccessStatusCode();
	}

	private static async Task<Run> SubmitAsync(Instance api, CancellationToken ct)
	{
		using var response = await api.User.PostAsJsonAsync("/api/runs", new { playbook = "playbooks/site.yml" }, ct);
		response.StatusCode.ShouldBe(HttpStatusCode.Created);
		return (await response.Content.ReadFromJsonAsync<Run>(Json, ct))!;
	}

	private static async Task<Assignment> AcquireAsync(Instance api, CancellationToken ct)
	{
		using var response = await api.Worker.PostAsync("/api/runner/acquire", null, ct);
		response.StatusCode.ShouldBe(HttpStatusCode.OK);
		return (await response.Content.ReadFromJsonAsync<Assignment>(ct))!;
	}

	private static async Task<Receipt> ReportAsync(Instance api, Progress progress, CancellationToken ct)
	{
		using var response = await api.Worker.PostAsJsonAsync("/api/runner/progress", progress, ct);
		response.EnsureSuccessStatusCode();
		return (await response.Content.ReadFromJsonAsync<Receipt>(ct))!;
	}

	/// <summary>One WebSocket without negotiation, like the SPA.</summary>
	private sealed class Browser(HubConnection hub) : IAsyncDisposable
	{
		private readonly Channel<string> _output = Channel.CreateUnbounded<string>();
		private readonly Channel<(Guid Id, string Status)> _changes = Channel.CreateUnbounded<(Guid, string)>();
		public HubConnection Hub => hub;

		public static async Task<Browser> ConnectAsync(Instance api, CancellationToken ct)
		{
			var hub = new HubConnectionBuilder().WithUrl(new Uri(api.User.BaseAddress!, "/hubs/runs"), options =>
			{
				options.SkipNegotiation = true;
				options.Transports = HttpTransportType.WebSockets;
				options.AccessTokenProvider = () => Task.FromResult(api.User.DefaultRequestHeaders.Authorization!.Parameter);
			}).Build();
			var browser = new Browser(hub);
			hub.On<JsonElement>("runChanged", run => browser._changes.Writer.TryWrite((run.GetProperty("id").GetGuid(), run.GetProperty("status").GetString()!)));
			hub.On<Guid, string, int, int>("runOutput", (_, chunk, _, _) => browser._output.Writer.TryWrite(chunk));
			await hub.StartAsync(ct);
			return browser;
		}

		public Task<string> NextOutputAsync(CancellationToken ct, TimeSpan? timeout = null) =>
			_output.Reader.ReadAsync(ct).AsTask().WaitAsync(timeout ?? TimeSpan.FromSeconds(10), ct);

		public async Task<string> NextChangeAsync(Guid run, CancellationToken ct)
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
			timeout.CancelAfter(TimeSpan.FromSeconds(10));
			while (true)
				if (await _changes.Reader.ReadAsync(timeout.Token) is var (id, status) && id == run) return status;
		}

		public ValueTask DisposeAsync() => hub.DisposeAsync();
	}

	public sealed class Instance(Process process, HttpClient user, HttpClient worker) : IAsyncDisposable
	{
		public HttpClient User => user;
		public HttpClient Worker => worker;

		/// <summary>No shutdown code runs, as in a power cut.</summary>
		public void Kill()
		{
			process.Kill(true);
			process.WaitForExit();
		}

		public ValueTask DisposeAsync()
		{
			if (!process.HasExited) Kill();
			process.Dispose();
			user.Dispose();
			worker.Dispose();
			return ValueTask.CompletedTask;
		}
	}

	/// <summary>MongoDB, Redis, a token issuer and the credentials every instance shares.</summary>
	public sealed class Cluster : IAsyncLifetime
	{
		private const string Audience = "ansible-ui";
		private const string Token = "0123456789abcdef0123456789abcdef"; // test value, gitleaks:allow
		private readonly TestMongo _mongo = new();
		private readonly RsaSecurityKey _issuerKey = new(RSA.Create(2048)) { KeyId = "test" };
		private readonly string _signingKey = Path.GetTempFileName();
		private WebApplication _issuer = null!;
		public TestRedis Redis { get; } = new();

		public async ValueTask InitializeAsync()
		{
			using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
			await File.WriteAllTextAsync(_signingKey, key.ExportPkcs8PrivateKeyPem());
			var builder = WebApplication.CreateSlimBuilder();
			_issuer = builder.Build();
			_issuer.Urls.Add("http://127.0.0.1:0");
			_issuer.MapGet("/.well-known/openid-configuration", () => Results.Json(new { issuer = _issuer.Urls.Single(), jwks_uri = _issuer.Urls.Single() + "/keys" }));
			var parameters = _issuerKey.Rsa.ExportParameters(false);
			_issuer.MapGet("/keys", () => Results.Json(new
			{
				keys = new[] { new { kty = "RSA", use = "sig", kid = "test", alg = "RS256", n = Base64UrlEncoder.Encode(parameters.Modulus), e = Base64UrlEncoder.Encode(parameters.Exponent) } }
			}));
			await Task.WhenAll(_mongo.StartAsync(), Redis.StartAsync(), _issuer.StartAsync());
		}

		public async Task<Instance> StartAsync(string database, CancellationToken ct)
		{
			var url = $"http://127.0.0.1:{LocalServer.FreePort()}";
			var info = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "AnsibleUi.Web.dll")])
			{
				WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false,
				Environment =
				{
					["ASPNETCORE_URLS"] = url, ["ASPNETCORE_ENVIRONMENT"] = "Production", ["Logging__LogLevel__Default"] = "Warning",
					["ConnectionStrings__MongoDB"] = _mongo.ConnectionString, ["Mongo__Database"] = database,
					["ConnectionStrings__Redis"] = Redis.ConnectionString, ["APP_VERSION"] = "main-test",
					["Auth__Authority"] = _issuer.Urls.Single(), ["Auth__Audience"] = Audience,
					["Runner__Subject"] = "operator", ["Runner__Audience"] = "test", ["Runner__SigningKeyPath"] = _signingKey,
					["Runner__TokenSha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Token)))
				}
			};
			var user = new HttpClient { BaseAddress = new Uri(url) };
			user.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
			{
				Issuer = _issuer.Urls.Single(), Audience = Audience, Expires = DateTime.UtcNow.AddMinutes(10),
				Claims = new Dictionary<string, object> { ["sub"] = "operator", ["name"] = "Operator" },
				SigningCredentials = new SigningCredentials(_issuerKey, SecurityAlgorithms.RsaSha256)
			}));
			var worker = new HttpClient { BaseAddress = new Uri(url) };
			worker.DefaultRequestHeaders.Add("X-Runner-Token", Token);
			var process = Process.Start(info)!;
			var instance = new Instance(process, user, worker);
			var deadline = Stopwatch.StartNew();
			while (true)
			{
				try
				{
					using var response = await user.GetAsync("/health", ct);
					if (response.IsSuccessStatusCode) return instance;
				}
				catch (HttpRequestException) when (!process.HasExited && deadline.Elapsed < TimeSpan.FromSeconds(30))
				{
					await Task.Delay(100, ct);
				}
			}
		}

		public async ValueTask DisposeAsync()
		{
			await _issuer.DisposeAsync();
			await _mongo.DisposeAsync();
			await Redis.DisposeAsync();
			_issuerKey.Rsa.Dispose();
			File.Delete(_signingKey);
		}
	}
}
