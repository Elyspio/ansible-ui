using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AnsibleUi.Abstractions.Models;
using AnsibleUi.Runner;
using Aspire.Hosting.Testing;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace AnsibleUi.E2E;

[CollectionDefinition(nameof(KeycloakE2ECollection), DisableParallelization = true)]
public sealed class KeycloakE2ECollection;

[Collection(nameof(KeycloakE2ECollection))]
public sealed class KeycloakE2ETests
{
	[Fact]
	public async Task UserCanSignInWithLocalKeycloakAndReadRunHistory()
	{
		var ct = TestContext.Current.CancellationToken;
		var appHost = await DistributedApplicationTestingBuilder.CreateAsync<Projects.AnsibleUi_AppHost>(["--E2E=true", "--ApiReplicas=2"], ct);
		await using var app = await appHost.BuildAsync(ct);
		await app.StartAsync(ct);

		await app.ResourceNotifications.WaitForResourceHealthyAsync("api", ct).WaitAsync(TimeSpan.FromMinutes(2), ct);
		using var api = app.CreateHttpClient("api");
		var unauthorized = await api.GetAsync("/api/runs", ct);
		unauthorized.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

		await app.ResourceNotifications.WaitForResourceHealthyAsync("front", ct).WaitAsync(TimeSpan.FromMinutes(2), ct);
		using var front = app.CreateHttpClient("front");
		var frontUrl = front.BaseAddress ?? throw new InvalidOperationException("Front endpoint unavailable.");

		using var playwright = await Playwright.CreateAsync();
		await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
		var page = await browser.NewPageAsync(new BrowserNewPageOptions { IgnoreHTTPSErrors = true });
		await page.GotoAsync(frontUrl.ToString());

		await page.Locator("#username").FillAsync("user");
		await page.Locator("#password").FillAsync("password");
		await page.Locator("#kc-login").ClickAsync();

		await Expect(page.GetByText("Dev User", new PageGetByTextOptions { Exact = true })).ToBeVisibleAsync();
		await page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { Name = "History" }).ClickAsync();
		await Expect(page.GetByRole(AriaRole.Heading, new PageGetByRoleOptions { Name = "History" })).ToBeVisibleAsync();
		await Expect(page.GetByText("No runs yet", new PageGetByTextOptions { Exact = true })).ToBeVisibleAsync();

		var approval = await ApproveRevisionWithPasskeyAsync(page, api, ct);

		var profile = new ScheduleProfile { Id = "security-audit",
			Playbook = "playbooks/audit.yml", Limit = "web", EveryHours = 24, OffsetMinutes = 150 };
		using var published = await api.PostAsJsonAsync("/api/runner/publish", new Publication(
			new(new string('a', 40), [Playbook.FromPath(profile.Playbook)], new([], [])), []), ct);
		published.EnsureSuccessStatusCode();
		using var journal = new Journal(":memory:");
		var gate = new ScheduleGate(journal, approval, [], new([profile.Playbook], ["", "web"]), "test", TimeProvider.System);
		await ReportAsync();
		await page.GetByRole(AriaRole.Link, new() { Name = "Schedules" }).ClickAsync();
		await Button("New schedule").ClickAsync();
		await page.GetByLabel("Name").FillAsync(profile.Id);
		await ChooseAsync("Playbook", profile.Playbook);
		await ChooseAsync("Target", "web");
		await page.GetByLabel("Time (UTC)").FillAsync("02:30");
		await Button("Sign and create").ClickAsync();
		await ApplyAsync();
		gate.Profiles.ShouldBe([profile]);
		await Expect(page.GetByRole(AriaRole.Heading, new() { Name = profile.Id })).ToBeVisibleAsync();
		await page.GetByRole(AriaRole.Button, new() { Name = "Pause", Exact = true }).ClickAsync();
		await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Resume" })).ToBeVisibleAsync();
		await page.SetViewportSizeAsync(390, 844);
		await page.GetByRole(AriaRole.Button, new() { Name = "Resume" }).ClickAsync();
		await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Pause", Exact = true })).ToBeVisibleAsync();
		await page.GetByRole(AriaRole.Button, new() { Name = "Run now" }).ClickAsync();
		await Expect(page.GetByRole(AriaRole.Dialog).GetByText("web", new() { Exact = true })).ToBeVisibleAsync();
		await Button("Cancel").ClickAsync();

		await Button("Edit " + profile.Id).ClickAsync();
		await ChooseAsync("Repeat", "Weekly");
		await ChooseAsync("Day", "Monday");
		await Button("Sign and save").ClickAsync();
		await ApplyAsync();
		gate.Profiles.ShouldBe([profile with { EveryHours = 168, OffsetMinutes = 4 * 1440 + 150 }]);
		await Expect(page.GetByText("Mondays at 02:30")).ToBeVisibleAsync();

		await Button("Delete " + profile.Id).ClickAsync();
		await Button("Sign and delete").ClickAsync();
		await ApplyAsync();
		gate.Profiles.ShouldBeEmpty();
		await Expect(page.GetByText("No schedules", new() { Exact = true })).ToBeVisibleAsync();

		ILocator Button(string name) => page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });

		async Task ChooseAsync(string field, string option)
		{
			await page.GetByRole(AriaRole.Combobox, new() { Name = field }).ClickAsync();
			await page.GetByRole(AriaRole.Option, new() { Name = option, Exact = true }).ClickAsync();
		}

		async Task ReportAsync()
		{
			using var reported = await api.PostAsJsonAsync("/api/runner/schedules", gate.State, ct);
			reported.EnsureSuccessStatusCode();
		}

		// Plays the loop of the worker.
		async Task ApplyAsync()
		{
			bool announced;
			do
			{
				using var poll = await api.PostAsync("/api/runner/acquire", null, ct);
				announced = poll.Headers.Contains("X-Schedule-Change");
			} while (!announced);
			using var taken = await api.PostAsync("/api/runner/schedule-change", null, ct);
			gate.TryApply((await taken.Content.ReadFromJsonAsync<SignedScheduleChange>(ct))!).ShouldBeTrue();
			await ReportAsync();
			await Expect(page.GetByRole(AriaRole.Dialog)).ToBeHiddenAsync();
		}
	}

	/// <summary>Real browser ceremonies against the real gate; only the worker process and Git are absent.</summary>
	private static async Task<ApprovalOptions> ApproveRevisionWithPasskeyAsync(IPage page, HttpClient api, CancellationToken ct)
	{
		var devtools = await page.Context.NewCDPSessionAsync(page);
		await devtools.SendAsync("WebAuthn.enable");
		await devtools.SendAsync("WebAuthn.addVirtualAuthenticator", new Dictionary<string, object>
		{
			["options"] = new Dictionary<string, object>
			{
				["protocol"] = "ctap2", ["transport"] = "internal", ["hasResidentKey"] = true,
				["hasUserVerification"] = true, ["isUserVerified"] = true
			}
		});
		ILocator Button(string name) => page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = name, Exact = true });

		// The API creates its status with the first request of the worker.
		var token = await File.ReadAllTextAsync(Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ansible-ui", "dev", "token"), ct);
		api.DefaultRequestHeaders.Add("X-Runner-Token", token.Trim());
		await PostAsync("publish", new Publication(new("known", [], new([], [])), []));
		await page.ReloadAsync();

		await Button("Créer une passkey d’approbation").ClickAsync();
		await Button("Créer la passkey").ClickAsync();
		var passkey = JsonSerializer.Deserialize<PasskeyOptions>(await page.Locator("[role=dialog] pre").InnerTextAsync())!;
		await Button("Fermer").ClickAsync();

		var options = new ApprovalOptions
		{
			RelyingPartyId = "localhost", Origin = new Uri(page.Url).GetLeftPart(UriPartial.Authority), Credentials = [passkey]
		}.Validate();
		using var journal = new Journal(":memory:");
		RevisionGate Gate(string diff) => new(journal, options, "known", "test", (_, _, _) => Task.FromResult<RevisionChanges?>(
			new([new("next", "Ada", "2026-01-01T00:00:00Z", "Change the site")], [new("M", "site.yml")], 0, diff, false)), TimeProvider.System);
		var gate = Gate("+changed line");
		await PostAsync("pending", await gate.CheckAsync("next", ct));

		await Button("Examiner").ClickAsync();
		await Expect(page.GetByText("Change the site")).ToBeVisibleAsync();
		await Expect(page.GetByText("+changed line")).ToBeVisibleAsync();

		// A compromised relay swaps the diff under the reader, for the same revision and with a consistent hash.
		await PostAsync("pending", await Gate("+other line").CheckAsync("next", ct));
		await Expect(page.GetByText("modifications ont changé")).ToBeVisibleAsync();
		await Expect(page.GetByText("+changed line")).ToBeVisibleAsync();
		await Expect(Button("Approuver")).ToBeDisabledAsync();
		await PostAsync("pending", await gate.CheckAsync("next", ct));

		await Button("Approuver").ClickAsync();
		await Expect(page.GetByText("Approbation transmise")).ToBeVisibleAsync();

		using var taken = await api.PostAsync("/api/runner/proof", null, ct);
		gate.TryApprove((await taken.Content.ReadFromJsonAsync<RevisionProof>(ct))!).ShouldBeTrue();
		(await gate.CheckAsync("next", ct)).ShouldBeNull();
		await PostAsync("publish", new Publication(new("next", [], new([], [])), []));
		await Expect(page.GetByText("Approbation transmise")).ToBeHiddenAsync();
		return options;

		async Task PostAsync<T>(string path, T body)
		{
			using var response = await api.PostAsJsonAsync("/api/runner/" + path, body, ct);
			response.EnsureSuccessStatusCode();
		}
	}
}
