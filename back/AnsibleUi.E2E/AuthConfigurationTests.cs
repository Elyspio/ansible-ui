using AnsibleUi.Web.Runner;
using AnsibleUi.Web.Auth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AnsibleUi.E2E;

public sealed class AuthConfigurationTests
{
	[Fact]
	public async Task MissingAuthority_PreventsApplicationStartup()
	{
		var ct = TestContext.Current.CancellationToken;
		using var host = CreateHost([
			new KeyValuePair<string, string?>("Auth:Audience", "ansible-ui"),
		]);

		var error = await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync(ct));

		error.Message.ShouldContain("Authority", Case.Sensitive);
	}

	[Fact]
	public async Task InvalidAuthority_PreventsApplicationStartup()
	{
		var ct = TestContext.Current.CancellationToken;
		using var host = CreateHost([
			new KeyValuePair<string, string?>("Auth:Authority", "keycloak/realms/ansible-ui"),
			new KeyValuePair<string, string?>("Auth:Audience", "ansible-ui"),
		]);

		var error = await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync(ct));

		error.Message.ShouldContain("HTTP(S)", Case.Sensitive);
	}

	[Fact]
	public async Task ValidAuthorityAndAudience_AllowApplicationStartup()
	{
		var ct = TestContext.Current.CancellationToken;
		using var host = CreateHost([
			new KeyValuePair<string, string?>("Auth:Authority", "http://localhost:8080/realms/ansible-ui"),
			new KeyValuePair<string, string?>("Auth:Audience", "ansible-ui"),
		]);

		await host.StartAsync(ct);
		await host.StopAsync(ct);
	}

	[Fact]
	public void Invalid_runner_hash_and_missing_key_fail_validation()
	{
		var builder = Host.CreateApplicationBuilder();
		builder.Configuration["Runner:TokenSha256"] = new string('z', 64);
		builder.Services.AddAnsibleUiRunnerApi(builder.Configuration);
		using var services = builder.Services.BuildServiceProvider();
		var error = Should.Throw<OptionsValidationException>(() => services.GetRequiredService<IOptions<RunnerOptions>>().Value);
		error.Message.ShouldContain("TokenSha256");
		error.Message.ShouldContain("SigningKeyPath");
	}

	private static IHost CreateHost(IEnumerable<KeyValuePair<string, string?>> settings)
	{
		var builder = Host.CreateApplicationBuilder();
		builder.Configuration.AddInMemoryCollection(settings);
		builder.Services.AddAnsibleUiAuth(builder.Configuration);
		return builder.Build();
	}
}
