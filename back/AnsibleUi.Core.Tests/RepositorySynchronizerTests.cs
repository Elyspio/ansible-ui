using AnsibleUi.Abstractions.Exceptions;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using AnsibleUi.Core.Services;
using AnsibleUi.Core.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace AnsibleUi.Core.Tests;

public sealed class RepositorySynchronizerTests
{
	[Fact]
	public async Task Repository_synchronizer_exposes_published_snapshot_through_its_interface()
	{
		var ct = TestContext.Current.CancellationToken;
		var gitRepository = new FakeGitRepository();
		IRepositorySynchronizer synchronizer = CreateSynchronizer(gitRepository, new FakeAnsibleRebond());

		var status = await synchronizer.SynchronizeAsync(ct);
		var snapshot = await synchronizer.GetSnapshotAsync(ct);

		status.IsDegraded.ShouldBeFalse();
		status.Revision.ShouldBe("abc123");
		snapshot.Revision.ShouldBe(status.Revision);
		snapshot.Playbooks.ShouldHaveSingleItem();
		snapshot.Inventory.Hosts.Select(host => host.Name).ShouldBe(["host-1"]);
	}

	[Fact]
	public async Task Initial_snapshot_is_shared_by_parallel_callers()
	{
		var ct = TestContext.Current.CancellationToken;
		var gitRepository = new FakeGitRepository();
		var ansibleRebond = new FakeAnsibleRebond();
		var synchronizer = CreateSynchronizer(gitRepository, ansibleRebond);

		var snapshots = await Task.WhenAll(
			Enumerable.Range(0, 8).Select(_ => synchronizer.GetSnapshotAsync(ct)));

		gitRepository.RemoteRevisionCalls.ShouldBe(1);
		gitRepository.SynchronizeCalls.ShouldBe(1);
		snapshots.ShouldAllBe(snapshot => snapshot.Revision == "abc123");
	}

	[Fact]
	public async Task Failed_probe_keeps_last_snapshot_and_marks_status_degraded()
	{
		var ct = TestContext.Current.CancellationToken;
		var gitRepository = new FakeGitRepository();
		var synchronizer = CreateSynchronizer(gitRepository, new FakeAnsibleRebond());
		var initial = await synchronizer.GetSnapshotAsync(ct);
		gitRepository.RemoteRevisionError = new IOException("Forge unavailable");

		var status = await synchronizer.SynchronizeAsync(ct);
		var stale = await synchronizer.GetSnapshotAsync(ct);

		stale.ShouldBeSameAs(initial);
		status.IsDegraded.ShouldBeTrue();
		status.Error.ShouldBe("Forge unavailable");
	}

	[Fact]
	public async Task Probe_waits_until_running_playbook_releases_repository()
	{
		var ct = TestContext.Current.CancellationToken;
		var gitRepository = new FakeGitRepository();
		var ansibleRebond = new FakeAnsibleRebond();
		var synchronizer = CreateSynchronizer(gitRepository, ansibleRebond);
		await synchronizer.GetSnapshotAsync(ct);
		ansibleRebond.ExecuteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		ansibleRebond.FinishExecute = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

		var run = synchronizer.ExecutePlaybookAsync("playbooks/site.yml", new RunOptions(), null, _ => Task.CompletedTask, ct);
		await ansibleRebond.ExecuteStarted.Task;
		gitRepository.RemoteRevision = "def456";
		var probe = synchronizer.SynchronizeAsync(ct);
		await Task.Delay(30, ct);

		gitRepository.SynchronizeCalls.ShouldBe(1);
		probe.IsCompleted.ShouldBeFalse();
		ansibleRebond.FinishExecute.SetResult();
		await Task.WhenAll(run, probe);
		gitRepository.SynchronizeCalls.ShouldBe(2);
	}

	[Fact]
	public async Task Run_resets_tracked_changes_even_when_remote_revision_is_unchanged()
	{
		var ct = TestContext.Current.CancellationToken;
		var gitRepository = new FakeGitRepository();
		var synchronizer = CreateSynchronizer(gitRepository, new FakeAnsibleRebond());
		await synchronizer.GetSnapshotAsync(ct);
		gitRepository.HasTrackedChanges = true;

		await synchronizer.ExecutePlaybookAsync(
			"playbooks/site.yml", new RunOptions(), null, _ => Task.CompletedTask, ct);

		gitRepository.SynchronizeCalls.ShouldBe(2);
	}

	[Fact]
	public async Task Unchanged_probe_publishes_status_without_repository_changed_event()
	{
		var ct = TestContext.Current.CancellationToken;
		var gitRepository = new FakeGitRepository();
		var notifier = new FakeNotifier();
		var synchronizer = CreateSynchronizer(gitRepository, new FakeAnsibleRebond(), notifier: notifier);
		await synchronizer.GetSnapshotAsync(ct);
		var changedEvents = notifier.RepositoryChangedCalls;

		await synchronizer.SynchronizeAsync(ct);

		notifier.RepositoryChangedCalls.ShouldBe(changedEvents);
		notifier.RepositoryStatusChangedCalls.ShouldBeGreaterThan(0);
	}

	[Fact]
	public async Task Run_reconciles_wrong_origin_or_branch_even_when_revision_is_unchanged()
	{
		var ct = TestContext.Current.CancellationToken;
		var gitRepository = new FakeGitRepository();
		var synchronizer = CreateSynchronizer(gitRepository, new FakeAnsibleRebond());
		await synchronizer.GetSnapshotAsync(ct);
		gitRepository.HasExpectedRepositoryConfiguration = false;

		await synchronizer.ExecutePlaybookAsync(
			"playbooks/site.yml", new RunOptions(), null, _ => Task.CompletedTask, ct);

		gitRepository.SynchronizeCalls.ShouldBe(2);
	}

	[Fact]
	public async Task Inventory_facts_merge_probed_values_and_flag_missing_hosts()
	{
		var ct = TestContext.Current.CancellationToken;
		var ansibleRebond = new FakeAnsibleRebond
		{
			Inventory = new Inventory(
				[new InventoryGroup("web", ["host-1", "host-2"], [])],
				[
					new InventoryHost("host-1", null, null, null, [], "unknown", null, null, null),
					new InventoryHost("host-2", null, null, null, [], "unknown", null, null, null),
				]),
			HostFacts = [new InventoryHostFacts("host-1", "reachable", "10.0.0.1", "Debian", "Debian", null, TimeSpan.FromHours(2))],
		};
		var synchronizer = CreateSynchronizer(new FakeGitRepository(), ansibleRebond);

		var inventory = await synchronizer.GetInventoryAsync(ct);

		var probed = inventory.Hosts.Where(host => host.Name == "host-1").ShouldHaveSingleItem();
		probed.Status.ShouldBe("reachable");
		probed.Ip.ShouldBe("10.0.0.1");
		probed.Uptime.ShouldBe(TimeSpan.FromHours(2));
		probed.Groups.ShouldBe(["web"]);
		probed.LastChecked.ShouldNotBeNull();
		var missing = inventory.Hosts.Where(host => host.Name == "host-2").ShouldHaveSingleItem();
		missing.Status.ShouldBe("unknown");
		missing.Error.ShouldBe("Fact probe returned no result for this host.");
		missing.LastChecked.ShouldNotBeNull();
	}

	[Fact]
	public async Task Inventory_facts_are_cached_between_calls()
	{
		var ct = TestContext.Current.CancellationToken;
		var ansibleRebond = new FakeAnsibleRebond();
		var synchronizer = CreateSynchronizer(new FakeGitRepository(), ansibleRebond);

		await synchronizer.GetInventoryAsync(ct);
		await synchronizer.GetInventoryAsync(ct);

		ansibleRebond.FactsCalls.ShouldBe(1);
	}

	[Fact]
	public async Task Snapshot_refresh_invalidates_the_facts_cache()
	{
		var ct = TestContext.Current.CancellationToken;
		var gitRepository = new FakeGitRepository();
		var ansibleRebond = new FakeAnsibleRebond();
		var synchronizer = CreateSynchronizer(gitRepository, ansibleRebond);
		await synchronizer.GetInventoryAsync(ct);

		gitRepository.RemoteRevision = "def456";
		await synchronizer.SynchronizeAsync(ct);
		await synchronizer.GetInventoryAsync(ct);

		ansibleRebond.FactsCalls.ShouldBe(2);
	}

	[Fact]
	public async Task Inventory_stays_available_while_a_playbook_holds_the_repository()
	{
		var ct = TestContext.Current.CancellationToken;
		var ansibleRebond = new FakeAnsibleRebond();
		var synchronizer = CreateSynchronizer(new FakeGitRepository(), ansibleRebond);
		await synchronizer.GetSnapshotAsync(ct);
		ansibleRebond.ExecuteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		ansibleRebond.FinishExecute = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var run = synchronizer.ExecutePlaybookAsync("playbooks/site.yml", new RunOptions(), null, _ => Task.CompletedTask, ct);
		await ansibleRebond.ExecuteStarted.Task;

		// Degrades to the structure-only inventory instead of queueing behind the run.
		var inventory = await synchronizer.GetInventoryAsync(ct);

		ansibleRebond.FactsCalls.ShouldBe(0);
		inventory.Hosts.ShouldAllBe(host => host.Status == "unknown");
		var vars = await synchronizer.GetHostVarsAsync("web-1", ct).WaitAsync(TimeSpan.FromSeconds(2), ct);
		vars.ShouldBe("abc123:inventory/host_vars/web-1/vars.yml");
		ansibleRebond.FinishExecute.SetResult();
		await run;
	}

	[Fact]
	public async Task Replica_serves_the_snapshot_another_replica_published_without_touching_git()
	{
		var ct = TestContext.Current.CancellationToken;
		var gitRepository = new FakeGitRepository();
		var ansibleRebond = new FakeAnsibleRebond();
		var state = new InMemoryRepositoryStateStore();
		var locks = new InMemoryDistributedLock();
		var first = CreateSynchronizer(gitRepository, ansibleRebond, state, locks);
		var second = CreateSynchronizer(gitRepository, ansibleRebond, state, locks);
		await first.SynchronizeAsync(ct);

		var snapshot = await second.GetSnapshotAsync(ct);
		var status = await second.GetStatusAsync(ct);

		snapshot.Revision.ShouldBe("abc123");
		status.Revision.ShouldBe("abc123");
		gitRepository.RemoteRevisionCalls.ShouldBe(1);
		gitRepository.SynchronizeCalls.ShouldBe(1);
	}

	[Fact]
	public async Task Replica_probe_does_not_resynchronize_a_revision_another_replica_published()
	{
		var ct = TestContext.Current.CancellationToken;
		var gitRepository = new FakeGitRepository();
		var ansibleRebond = new FakeAnsibleRebond();
		var state = new InMemoryRepositoryStateStore();
		var locks = new InMemoryDistributedLock();
		var first = CreateSynchronizer(gitRepository, ansibleRebond, state, locks);
		var second = CreateSynchronizer(gitRepository, ansibleRebond, state, locks);
		await first.SynchronizeAsync(ct);
		gitRepository.RemoteRevision = "def456";
		await first.SynchronizeAsync(ct);

		await second.SynchronizeAsync(ct);

		gitRepository.SynchronizeCalls.ShouldBe(2);
		(await second.GetSnapshotAsync(ct)).Revision.ShouldBe("def456");
	}

	[Fact]
	public async Task Probe_on_one_replica_waits_for_a_playbook_running_on_another()
	{
		var ct = TestContext.Current.CancellationToken;
		var gitRepository = new FakeGitRepository();
		var ansibleRebond = new FakeAnsibleRebond();
		var state = new InMemoryRepositoryStateStore();
		var locks = new InMemoryDistributedLock();
		var executing = CreateSynchronizer(gitRepository, ansibleRebond, state, locks);
		var probing = CreateSynchronizer(gitRepository, ansibleRebond, state, locks);
		await executing.GetSnapshotAsync(ct);
		ansibleRebond.ExecuteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		ansibleRebond.FinishExecute = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

		var run = executing.ExecutePlaybookAsync("playbooks/site.yml", new RunOptions(), null, _ => Task.CompletedTask, ct);
		await ansibleRebond.ExecuteStarted.Task;
		(await probing.GetStatusAsync(ct)).IsRunningPlaybook.ShouldBeTrue();
		gitRepository.RemoteRevision = "def456";
		var probe = probing.SynchronizeAsync(ct);
		await Task.Delay(50, ct);

		probe.IsCompleted.ShouldBeFalse();
		gitRepository.SynchronizeCalls.ShouldBe(1);
		ansibleRebond.FinishExecute.SetResult();
		await Task.WhenAll(run, probe);
		gitRepository.SynchronizeCalls.ShouldBe(2);
		(await executing.GetSnapshotAsync(ct)).Revision.ShouldBe("def456");
		(await probing.GetStatusAsync(ct)).IsRunningPlaybook.ShouldBeFalse();
	}

	[Fact]
	public async Task Inventory_degrades_while_another_replica_runs_a_playbook()
	{
		var ct = TestContext.Current.CancellationToken;
		var ansibleRebond = new FakeAnsibleRebond();
		var state = new InMemoryRepositoryStateStore();
		var locks = new InMemoryDistributedLock();
		var executing = CreateSynchronizer(new FakeGitRepository(), ansibleRebond, state, locks);
		var serving = CreateSynchronizer(new FakeGitRepository(), ansibleRebond, state, locks);
		await executing.GetSnapshotAsync(ct);
		ansibleRebond.ExecuteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		ansibleRebond.FinishExecute = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var run = executing.ExecutePlaybookAsync("playbooks/site.yml", new RunOptions(), null, _ => Task.CompletedTask, ct);
		await ansibleRebond.ExecuteStarted.Task;

		var inventory = await serving.GetInventoryAsync(ct);

		ansibleRebond.FactsCalls.ShouldBe(0);
		inventory.Hosts.ShouldAllBe(host => host.Status == "unknown");
		ansibleRebond.FinishExecute.SetResult();
		await run;
	}

	[Fact]
	public async Task Lost_repository_lock_stops_the_playbook_and_clears_the_running_flag()
	{
		var ct = TestContext.Current.CancellationToken;
		var ansibleRebond = new FakeAnsibleRebond();
		var state = new InMemoryRepositoryStateStore();
		var locks = new InMemoryDistributedLock();
		var synchronizer = CreateSynchronizer(new FakeGitRepository(), ansibleRebond, state, locks);
		await synchronizer.GetSnapshotAsync(ct);
		ansibleRebond.ExecuteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		ansibleRebond.FinishExecute = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var run = synchronizer.ExecutePlaybookAsync("playbooks/site.yml", new RunOptions(), null, _ => Task.CompletedTask, ct);
		await ansibleRebond.ExecuteStarted.Task;

		locks.Expire(LockNames.Repository);

		var error = await Should.ThrowAsync<InvalidOperationException>(run);
		error.Message.ShouldContain("Lost the repository lock");
		(await state.GetStatusAsync(ct)).IsRunningPlaybook.ShouldBeFalse();
	}

	[Fact]
	public async Task Replica_recreates_a_missing_clone_although_its_revision_is_published()
	{
		var ct = TestContext.Current.CancellationToken;
		var gitRepository = new FakeGitRepository();
		var ansibleRebond = new FakeAnsibleRebond();
		var state = new InMemoryRepositoryStateStore();
		var locks = new InMemoryDistributedLock();
		await CreateSynchronizer(gitRepository, ansibleRebond, state, locks).SynchronizeAsync(ct);
		gitRepository.MissingClone = true; // Rebond reprovisioned, MongoDB kept

		var status = await CreateSynchronizer(gitRepository, ansibleRebond, state, locks).SynchronizeAsync(ct);

		status.IsDegraded.ShouldBeFalse();
		gitRepository.SynchronizeCalls.ShouldBe(2);
		gitRepository.MissingClone.ShouldBeFalse();
	}

	[Fact]
	public async Task Run_recreates_a_missing_clone()
	{
		var ct = TestContext.Current.CancellationToken;
		var gitRepository = new FakeGitRepository();
		var synchronizer = CreateSynchronizer(gitRepository, new FakeAnsibleRebond());
		await synchronizer.GetSnapshotAsync(ct);
		gitRepository.MissingClone = true;

		await synchronizer.ExecutePlaybookAsync("playbooks/site.yml", new RunOptions(), null, _ => Task.CompletedTask, ct);

		gitRepository.SynchronizeCalls.ShouldBe(2);
	}

	[Fact]
	public async Task Facts_probed_under_a_lost_lease_are_dropped()
	{
		var ct = TestContext.Current.CancellationToken;
		var ansibleRebond = new FakeAnsibleRebond
		{
			HostFacts = [new InventoryHostFacts("host-1", "reachable", "10.0.0.1", "Debian", "Debian", null, null)],
			FactsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
			FactsGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
		};
		var locks = new InMemoryDistributedLock();
		var synchronizer = CreateSynchronizer(new FakeGitRepository(), ansibleRebond, locks: locks);
		await synchronizer.GetSnapshotAsync(ct);
		var probe = synchronizer.GetInventoryAsync(ct);
		await ansibleRebond.FactsStarted.Task;

		locks.Expire(LockNames.Repository);
		var inventory = await probe;

		inventory.Hosts.ShouldAllBe(host => host.Status == "unknown");
		ansibleRebond.FactsGate = null;
		(await synchronizer.GetInventoryAsync(ct)).Hosts.Single().Status.ShouldBe("reachable");
		ansibleRebond.FactsCalls.ShouldBe(2);
	}

	[Fact]
	public async Task Stale_run_activity_of_a_dead_executor_is_cleared()
	{
		var ct = TestContext.Current.CancellationToken;
		var state = new InMemoryRepositoryStateStore();
		await state.UpdateStatusAsync(status => status with { IsRunningPlaybook = true }, ct);
		var notifier = new FakeNotifier();
		var synchronizer = CreateSynchronizer(new FakeGitRepository(), new FakeAnsibleRebond(), state, notifier: notifier);

		await synchronizer.ClearStaleRunActivityAsync(ct);

		(await state.GetStatusAsync(ct)).IsRunningPlaybook.ShouldBeFalse();
		notifier.RepositoryStatusChangedCalls.ShouldBe(1);
	}

	/// <summary>Synchronizers sharing <paramref name="state" /> and <paramref name="locks" /> stand for API replicas.</summary>
	private static RepositorySynchronizer CreateSynchronizer(
		FakeGitRepository gitRepository,
		FakeAnsibleRebond ansibleRebond,
		InMemoryRepositoryStateStore? state = null,
		InMemoryDistributedLock? locks = null,
		FakeNotifier? notifier = null) => new(
		gitRepository,
		new FakeFiles(),
		ansibleRebond,
		state ?? new InMemoryRepositoryStateStore(),
		locks ?? new InMemoryDistributedLock(),
		notifier ?? new FakeNotifier(),
		NullLogger<RepositorySynchronizer>.Instance);

	[Theory]
	[InlineData("web;cat /etc/shadow")]
	[InlineData("..")]
	[InlineData("foo/bar")]
	public async Task Host_vars_rejects_unsafe_names(string host)
	{
		var synchronizer = CreateSynchronizer(new FakeGitRepository(), new FakeAnsibleRebond());
		var error = await Should.ThrowAsync<HttpException>(() => synchronizer.GetHostVarsAsync(host, TestContext.Current.CancellationToken));
		error.StatusCode.ShouldBe(400);
	}

	private sealed class FakeFiles : IRepositoryFiles
	{
		public Task<IReadOnlyList<string>> ListFilesAsync(string revision, CancellationToken ct = default) => throw new NotSupportedException();
		public Task<RepositoryFile> ReadFileAsync(string revision, string path, CancellationToken ct = default) =>
			Task.FromResult(new RepositoryFile(path, $"{revision}:{path}", "", 0, false, false, false));
	}

	private sealed class FakeGitRepository : IGitRepository
	{
		public int RemoteRevisionCalls { get; private set; }
		public int SynchronizeCalls { get; private set; }
		public string RemoteRevision { get; set; } = "abc123";
		public Exception? RemoteRevisionError { get; set; }
		public TaskCompletionSource? ExecuteStarted { get; set; }
		public TaskCompletionSource? FinishExecute { get; set; }

		public async Task<string> GetRemoteRevisionAsync(CancellationToken ct = default)
		{
			RemoteRevisionCalls++;
			await Task.Delay(20, ct);
			if (RemoteRevisionError is not null) throw RemoteRevisionError;
			return RemoteRevision;
		}

		public Task SynchronizeAsync(CancellationToken ct = default)
		{
			SynchronizeCalls++;
			MissingClone = false;
			return Task.CompletedTask;
		}

		public Task<string> GetLocalRevisionAsync(CancellationToken ct = default) => Task.FromResult(RemoteRevision);
		public bool HasTrackedChanges { get; set; }
		/// <summary>No clone on Rebond: no configuration, and its working tree cannot be inspected.</summary>
		public bool MissingClone { get; set; }
		public Task<bool> HasTrackedChangesAsync(CancellationToken ct = default) =>
			MissingClone ? throw new InvalidOperationException("not a git repository") : Task.FromResult(HasTrackedChanges);
		public bool HasExpectedRepositoryConfiguration { get; set; } = true;
		public Task<bool> HasExpectedConfigurationAsync(CancellationToken ct = default) =>
			Task.FromResult(HasExpectedRepositoryConfiguration && !MissingClone);
	}

	private sealed class FakeAnsibleRebond : IAnsibleRebond
	{
		public TaskCompletionSource? ExecuteStarted { get; set; }
		public TaskCompletionSource? FinishExecute { get; set; }
		public Inventory Inventory { get; set; } =
			new([], [new InventoryHost("host-1", null, null, null, [], "unknown", null, null, null)]);
		public IReadOnlyList<InventoryHostFacts> HostFacts { get; set; } = [];
		public int FactsCalls { get; private set; }
		public TaskCompletionSource? FactsStarted { get; set; }
		public TaskCompletionSource? FactsGate { get; set; }

		public Task<IReadOnlyList<Playbook>> ListPlaybooksAsync(CancellationToken ct = default) =>
			Task.FromResult<IReadOnlyList<Playbook>>([new("playbooks/site.yml", "site", "base")]);

		public Task<Inventory> GetInventoryAsync(CancellationToken ct = default) =>
			Task.FromResult(Inventory);

		public Task<InventoryValidation> ValidateInventoryAsync(string workingDirectory, CancellationToken ct = default) =>
			throw new NotSupportedException();

		public async Task<IReadOnlyList<InventoryHostFacts>> GetInventoryHostFactsAsync(CancellationToken ct = default)
		{
			FactsCalls++;
			FactsStarted?.TrySetResult();
			if (FactsGate is not null) await FactsGate.Task.WaitAsync(ct);
			return HostFacts;
		}


		public async Task<int> ExecutePlaybookAsync(string playbook, RunOptions options, string? workingDirectory, Func<string, Task> onOutput, CancellationToken ct)
		{
			ExecuteStarted?.SetResult();
			if (FinishExecute is not null) await FinishExecute.Task.WaitAsync(ct);
			return 0;
		}
	}

	private sealed class FakeNotifier : IRealtimeNotifier
	{
		public int RepositoryChangedCalls { get; private set; }
		public int RepositoryStatusChangedCalls { get; private set; }
		public Task RunOutputAsync(Guid runId, string chunk) => Task.CompletedTask;
		public Task RunChangedAsync(Run run) => Task.CompletedTask;
		public Task RepositoryChangedAsync(RepositoryStatus status)
		{
			RepositoryChangedCalls++;
			return Task.CompletedTask;
		}
		public Task RepositoryStatusChangedAsync(RepositoryStatus status)
		{
			RepositoryStatusChangedCalls++;
			return Task.CompletedTask;
		}
		public Task DraftChangedAsync(Draft draft) => Task.CompletedTask;
	}
}
