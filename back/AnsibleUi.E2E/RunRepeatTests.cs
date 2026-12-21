using System.Security.Claims;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using AnsibleUi.Core.Services;
using AnsibleUi.Web.Auth;
using AnsibleUi.Web.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AnsibleUi.E2E;

public sealed class RunRepeatTests
{
	[Fact]
	public async Task Repeat_submits_saved_settings_with_a_new_identity_and_empty_results()
	{
		var source = Original(false);
		var repository = new FakeRepository(source);
		var notifier = new FakeNotifier();
		using var services = new ServiceCollection().AddSingleton<IRunRepository>(repository)
			.AddSingleton<IRealtimeNotifier>(notifier).BuildServiceProvider();
		using var launcher = new RunLauncher(services, new UnusedLocks(), NullLogger<RunLauncher>.Instance);
		var controller = Controller(repository, launcher);

		var result = (await controller.Repeat(source.Id, TestContext.Current.CancellationToken)).ShouldBeOfType<CreatedAtActionResult>();
		var repeated = result.Value.ShouldBeOfType<Run>();

		repeated.Id.ShouldNotBe(source.Id);
		repeated.Playbook.ShouldBe(source.Playbook);
		repeated.Options.ShouldBe(source.Options);
		repeated.Draft.ShouldBe(source.Draft);
		repeated.RequestedBy.ShouldBe("Current User");
		repeated.Status.ShouldBe(RunStatus.Queued);
		repeated.StartedAt.ShouldBeNull();
		repeated.FinishedAt.ShouldBeNull();
		repeated.ExitCode.ShouldBeNull();
		repeated.Output.ShouldBeEmpty();
		repeated.Recap.ShouldBeEmpty();
		repository.Inserted.ShouldHaveSingleItem().ShouldBeSameAs(repeated);
		notifier.Changed.ShouldHaveSingleItem().ShouldBeSameAs(repeated);
		source.Status.ShouldBe(RunStatus.Failed);
		source.Output.ShouldBe(["original log"]);
	}

	[Fact]
	public async Task Repeat_of_a_draft_is_always_forbidden()
	{
		var source = Original(draftRun: true);
		var repository = new FakeRepository(source);
		using var services = new ServiceCollection().BuildServiceProvider();
		using var launcher = new RunLauncher(services, new UnusedLocks(), NullLogger<RunLauncher>.Instance);

		(await Controller(repository, launcher).Repeat(source.Id, TestContext.Current.CancellationToken)).ShouldBeOfType<ForbidResult>();

		repository.Inserted.ShouldBeEmpty();
	}

	[Fact]
	public async Task Repeat_of_a_missing_run_returns_not_found()
	{
		var repository = new FakeRepository(null);
		using var services = new ServiceCollection().BuildServiceProvider();
		using var launcher = new RunLauncher(services, new UnusedLocks(), NullLogger<RunLauncher>.Instance);

		(await Controller(repository, launcher).Repeat(Guid.NewGuid(), TestContext.Current.CancellationToken)).ShouldBeOfType<NotFoundResult>();

		repository.Inserted.ShouldBeEmpty();
	}

	private static RunsController Controller(IRunRepository repository, RunLauncher launcher) =>
		new(repository, launcher, new TestSigner())
		{
			ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("name", "Current User")], "test"))
			} }
		};

	private static Run Original(bool draftRun) => new()
	{
		Playbook = "playbooks/web.yml",
		Options = new RunOptions { Limit = "web:&prod:!maintenance", Check = true, Diff = true },
		RequestedBy = "Original User",
		Draft = draftRun ? new DraftRunSource(Guid.NewGuid(), "Old draft", "ansible-ui/dev/old", new string('a', 40), "https://git.example/pulls/7") : null,
		Status = RunStatus.Failed,
		StartedAt = DateTime.UtcNow.AddHours(-1),
		FinishedAt = DateTime.UtcNow,
		ExitCode = 2,
		Output = ["original log"],
		Recap = [new HostRecap("web-1", 1, 0, 0, 1, 0)]
	};

	private sealed class TestSigner : Web.Runner.IJobSigner
	{
		public Task AuthorizeAsync(Run run, ClaimsPrincipal user, CancellationToken ct) => Task.CompletedTask;
	}

	private sealed class FakeRepository(Run? source) : IRunRepository
	{
		public List<Run> Inserted { get; } = [];
		public Task<Run?> GetAsync(Guid id, CancellationToken ct = default) => Task.FromResult(source?.Id == id ? source : null);
		public Task InsertAsync(Run run, CancellationToken ct = default) { Inserted.Add(run); return Task.CompletedTask; }
		public Task<IReadOnlyList<Run>> ListAsync(int skip, int take, CancellationToken ct = default) => throw new NotSupportedException();
		public Task SetStatusAsync(Guid id, RunStatus status, DateTime? startedAt = null, DateTime? finishedAt = null, int? exitCode = null, CancellationToken ct = default) => throw new NotSupportedException();
		public Task AppendOutputAsync(Guid id, string chunk, CancellationToken ct = default) => throw new NotSupportedException();
		public Task SetRecapAsync(Guid id, IReadOnlyList<HostRecap> recap, CancellationToken ct = default) => throw new NotSupportedException();
		public Task<bool> HasPendingAsync(CancellationToken ct = default) => throw new NotSupportedException();
		public Task<Run?> ClaimNextQueuedAsync(DateTime startedAt, CancellationToken ct = default) => throw new NotSupportedException();
		public Task<bool> CancelQueuedAsync(Guid id, DateTime finishedAt, CancellationToken ct = default) => throw new NotSupportedException();
		public Task<bool> RequestCancelAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
		public Task<bool> IsCancelRequestedAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
		public Task<IReadOnlyList<Run>> InterruptRunningAsync(string message, DateTime finishedAt, CancellationToken ct = default) => throw new NotSupportedException();
	}

	/// <summary>Submitting never locks: only the executor loop, not started here, does.</summary>
	private sealed class UnusedLocks : IDistributedLock
	{
		public Task<IDistributedLease?> TryAcquireAsync(string name, TimeSpan wait, CancellationToken ct = default) => throw new NotSupportedException();
	}

	private sealed class FakeNotifier : IRealtimeNotifier
	{
		public List<Run> Changed { get; } = [];
		public Task RunChangedAsync(Run run) { Changed.Add(run); return Task.CompletedTask; }
		public Task RunOutputAsync(Guid runId, string chunk) => throw new NotSupportedException();
		public Task RepositoryChangedAsync(RepositoryStatus status) => throw new NotSupportedException();
		public Task RepositoryStatusChangedAsync(RepositoryStatus status) => throw new NotSupportedException();
	}
}
