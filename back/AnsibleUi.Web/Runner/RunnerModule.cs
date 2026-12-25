using System.Security.Claims;
using System.Security.Cryptography;
using AnsibleUi.Core.Services;
using AnsibleUi.Abstractions.Exceptions;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using Microsoft.Extensions.Options;
using AnsibleUi.Adapters.MongoDB.Repositories;
using System.ComponentModel.DataAnnotations;

namespace AnsibleUi.Web.Runner;

public interface IJobSigner
{
	Task AuthorizeAsync(Run run, ClaimsPrincipal user, CancellationToken ct);
}

public sealed class JobSigner(RunnerCredentials credentials, RunnerStore store, IOptions<Auth.AuthOptions> auth) : IJobSigner
{
	public async Task AuthorizeAsync(Run run, ClaimsPrincipal user, CancellationToken ct)
	{
		var subject = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");
		if (string.IsNullOrEmpty(subject) || subject != credentials.Options.Subject)
			throw HttpException.Forbidden("Operator not authorized");
		var state = await store.ReadAsync(ct);
		if (state.Unapproved) throw HttpException.Conflict("Git revision pending approval");
		var snapshot = state.Publication.Snapshot;
		if (await store.IsStaleAsync(state.Updated, ct) || !snapshot.Playbooks.Any(p => p.Path == run.Playbook))
			throw HttpException.Conflict("Refresh the published playbooks on the Rebond");
		run.Revision = snapshot.Revision;
		run.Authorization = credentials.Sign(new Manifest(run.Id, credentials.Options.Audience,
			auth.Value.Authority, subject, snapshot.Revision, run.Playbook, run.Options, DateTimeOffset.UtcNow.AddMinutes(credentials.Options.LifetimeMinutes)));
	}
}

public sealed class RunnerOptions
{
	[Required] public string Subject { get; set; } = "";
	[Required] public string Audience { get; set; } = "";
	[Required, RegularExpression("[a-fA-F0-9]{64}")] public string TokenSha256 { get; set; } = "";
	[Required] public string SigningKeyPath { get; set; } = "";
	[Range(1, 60)] public int LifetimeMinutes { get; set; } = 30;
}

public sealed class RunnerCredentials : IDisposable
{
	private readonly ECDsa _key = ECDsa.Create();
	public RunnerOptions Options { get; }
	public byte[] Hash { get; }

	public RunnerCredentials(IOptions<RunnerOptions> options)
	{
		Options = options.Value;
		Hash = Convert.FromHexString(Options.TokenSha256);
		_key.ImportFromPem(File.ReadAllText(Options.SigningKeyPath));
		_ = _key.SignData([], HashAlgorithmName.SHA256);
	}

	public SignedJob Sign(Manifest manifest)
	{
		lock (_key) return SignedJob.Sign(manifest, _key);
	}

	public void Dispose() => _key.Dispose();
}

public static class RunnerModule
{
	public static IServiceCollection AddAnsibleUiRunnerApi(this IServiceCollection services, IConfiguration config)
	{
		services.AddOptions<RunnerOptions>().Bind(config.GetSection("Runner")).ValidateDataAnnotations()
			.Validate(o => File.Exists(o.SigningKeyPath), "Runner signing key missing").ValidateOnStart();
		services.AddSingleton<RunnerCredentials>();
		services.AddSingleton<RunnerStore>();
		services.AddSingleton<IRunnerQueue>(sp => sp.GetRequiredService<RunnerStore>());
		services.AddSingleton<IPublishedRepository>(sp => sp.GetRequiredService<RunnerStore>());
		services.AddSingleton<IRepositoryFiles>(sp => sp.GetRequiredService<RunnerStore>());
		services.AddSingleton<RunLauncher>();
		services.AddSingleton<RunnerDelivery>();
		services.AddSingleton<IJobSigner, JobSigner>();
		services.AddHostedService<InitializeRunner>();
		return services;
	}

	private sealed class InitializeRunner(RunnerStore store, RunnerCredentials credentials) : IHostedService
	{
		public Task StartAsync(CancellationToken ct)
		{
			_ = credentials.Hash;
			return store.EnsureIndexAsync(ct);
		}
		public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
	}
}
