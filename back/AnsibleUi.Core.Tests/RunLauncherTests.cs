using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using AnsibleUi.Core.Services;
using AnsibleUi.Core.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace AnsibleUi.Core.Tests;

/// <summary>Several launchers over one run repository and one lock store stand for API replicas.</summary>
public sealed class RunLauncherTests : IAsyncDisposable
{
	private readonly InMemoryRunRepository _runs = new();
	private readonly InMemoryDistributedLock _locks = new();
	private readonly FakeSynchronizer _synchronizer = new();
	private readonly List<(RunLauncher Launcher, ServiceProvider Services)> _replicas = [];

	[Fact]
	public async Task Two_replicas_execute_one_run_at_a_time_in_submission_order()
	{
		var ct = TestContext.Current.CancellationToken;
		var first = await StartReplicaAsync();
		var second = await StartReplicaAsync();
		_synchronizer.Duration = TimeSpan.FromMilliseconds(30);

		var submitted = new List<Run>();
		for (var i = 0; i < 4; i++)
		{
			submitted.Add(await (i % 2 == 0 ? first : second).SubmitAsync($"playbooks/{i}.yml", new RunOptions(), "user", ct: ct));
			await Task.Delay(2, ct);
		}

		await EventuallyAsync(() => _runs.Runs.All(run => run.Status == RunStatus.Succeeded));
		_synchronizer.MaxConcurrency.ShouldBe(1);
		_synchronizer.Executed.ShouldBe(submitted.Select(run => run.Playbook));
	}

	[Fact]
	public async Task Cancel_received_by_another_replica_stops_the_running_run()
	{
		var ct = TestContext.Current.CancellationToken;
		var executing = await StartReplicaAsync();
		_synchronizer.Block = true;
		var run = await executing.SubmitAsync("playbooks/site.yml", new RunOptions(), "user", ct: ct);
		await EventuallyAsync(() => _synchronizer.Running == 1);
		var other = await StartReplicaAsync();

		await other.CancelAsync(run.Id, ct);

		await EventuallyAsync(() => Status(run.Id) == RunStatus.Canceled);
	}

	[Fact]
	public async Task Queued_run_is_canceled_from_any_replica()
	{
		var ct = TestContext.Current.CancellationToken;
		var launcher = CreateReplica(); // not started: the Run stays Queued
		var run = await launcher.SubmitAsync("playbooks/site.yml", new RunOptions(), "user", ct: ct);

		await CreateReplica().CancelAsync(run.Id, ct);

		Status(run.Id).ShouldBe(RunStatus.Canceled);
	}

	[Fact]
	public async Task Running_run_of_a_live_replica_is_not_interrupted_by_another_starting()
	{
		var ct = TestContext.Current.CancellationToken;
		var executing = await StartReplicaAsync();
		_synchronizer.Block = true;
		var run = await executing.SubmitAsync("playbooks/site.yml", new RunOptions(), "user", ct: ct);
		await EventuallyAsync(() => _synchronizer.Running == 1);

		await StartReplicaAsync();
		await Task.Delay(100, ct);

		Status(run.Id).ShouldBe(RunStatus.Running);
		_synchronizer.Release();
		await EventuallyAsync(() => Status(run.Id) == RunStatus.Succeeded);
	}

	[Fact]
	public async Task Replica_taking_over_interrupts_the_run_of_a_dead_executor_then_runs_the_queue()
	{
		var orphan = new Run { Playbook = "playbooks/orphan.yml", Options = new RunOptions(), RequestedBy = "user", Status = RunStatus.Running };
		var queued = new Run { Playbook = "playbooks/next.yml", Options = new RunOptions(), RequestedBy = "user", CreatedAt = DateTime.UtcNow.AddSeconds(1) };
		await _runs.InsertAsync(orphan, TestContext.Current.CancellationToken);
		await _runs.InsertAsync(queued, TestContext.Current.CancellationToken);

		await StartReplicaAsync();

		await EventuallyAsync(() => Status(queued.Id) == RunStatus.Succeeded);
		var interrupted = _runs.Runs.Single(run => run.Id == orphan.Id);
		interrupted.Status.ShouldBe(RunStatus.Interrupted);
		interrupted.FinishedAt.ShouldNotBeNull();
		string.Concat(interrupted.Output).ShouldContain("[ansible-ui] Interrupted");
		_synchronizer.StaleActivityClears.ShouldBeGreaterThan(0);
	}

	[Fact]
	public async Task Stopping_replica_marks_its_running_run_interrupted_and_frees_the_executor()
	{
		var ct = TestContext.Current.CancellationToken;
		var executing = await StartReplicaAsync();
		_synchronizer.Block = true;
		var run = await executing.SubmitAsync("playbooks/site.yml", new RunOptions(), "user", ct: ct);
		await EventuallyAsync(() => _synchronizer.Running == 1);

		await executing.StopAsync(ct);

		Status(run.Id).ShouldBe(RunStatus.Interrupted);
		string.Concat(_runs.Runs.Single(r => r.Id == run.Id).Output).ShouldContain("[ansible-ui] Interrupted");
		_locks.IsHeld(LockNames.RunExecutor).ShouldBeFalse();
	}

	[Fact]
	public async Task Lost_executor_lock_fails_the_running_run()
	{
		var ct = TestContext.Current.CancellationToken;
		var executing = await StartReplicaAsync();
		_synchronizer.Block = true;
		var run = await executing.SubmitAsync("playbooks/site.yml", new RunOptions(), "user", ct: ct);
		await EventuallyAsync(() => _synchronizer.Running == 1);

		_locks.Expire(LockNames.RunExecutor);

		await EventuallyAsync(() => Status(run.Id) == RunStatus.Failed);
		string.Concat(_runs.Runs.Single(r => r.Id == run.Id).Output).ShouldContain("Lost the Run executor lock");
	}

	public async ValueTask DisposeAsync()
	{
		_synchronizer.Release();
		foreach (var (launcher, services) in _replicas)
		{
			await launcher.StopAsync(CancellationToken.None);
			launcher.Dispose();
			await services.DisposeAsync();
		}
	}

	private RunStatus Status(Guid id) => _runs.Runs.Single(run => run.Id == id).Status;

	private RunLauncher CreateReplica()
	{
		var services = new ServiceCollection()
			.AddSingleton<IRunRepository>(_runs)
			.AddSingleton<IRepositorySynchronizer>(_synchronizer)
			.AddSingleton<IRealtimeNotifier, NullNotifier>()
			.BuildServiceProvider();
		var launcher = new RunLauncher(services, _locks, NullLogger<RunLauncher>.Instance)
		{
			PollInterval = TimeSpan.FromMilliseconds(10),
			CancelPollInterval = TimeSpan.FromMilliseconds(10)
		};
		_replicas.Add((launcher, services));
		return launcher;
	}

	private async Task<RunLauncher> StartReplicaAsync()
	{
		var launcher = CreateReplica();
		await launcher.StartAsync(TestContext.Current.CancellationToken);
		return launcher;
	}

	private static async Task EventuallyAsync(Func<bool> condition)
	{
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		while (!condition())
			await Task.Delay(10, timeout.Token);
	}

	/// <summary>Stands for Rebond: records which Playbooks run, and how many at once.</summary>
	private sealed class FakeSynchronizer : IRepositorySynchronizer
	{
		private readonly Lock _lock = new();
		private TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private int _running;

		public TimeSpan Duration { get; set; }
		public bool Block { get; set; }
		public int Running => Volatile.Read(ref _running);
		public int MaxConcurrency { get; private set; }
		public List<string> Executed { get; } = [];

		public void Release() => _release.TrySetResult();

		public async Task<int> ExecutePlaybookAsync(string playbook, RunOptions options, string? workingDirectory, Func<string, Task> onOutput, CancellationToken ct)
		{
			lock (_lock)
			{
				MaxConcurrency = Math.Max(MaxConcurrency, ++_running);
				Executed.Add(playbook);
			}
			try
			{
				await onOutput("ok\n");
				if (Block) await _release.Task.WaitAsync(ct);
				else await Task.Delay(Duration, ct);
				return 0;
			}
			finally
			{
				lock (_lock) _running--;
			}
		}

		public Task<RepositoryStatus> GetStatusAsync(CancellationToken ct = default) => Task.FromResult(RepositoryStatus.Initial);
		public Task<RepositorySnapshot> GetSnapshotAsync(CancellationToken ct = default) => throw new NotSupportedException();
		public Task<Inventory> GetInventoryAsync(CancellationToken ct = default) => throw new NotSupportedException();
		public Task<RepositoryStatus> SynchronizeAsync(CancellationToken ct = default) => throw new NotSupportedException();
		public Task<string?> GetHostVarsAsync(string host, CancellationToken ct = default) => throw new NotSupportedException();
		public int StaleActivityClears;
		public Task ClearStaleRunActivityAsync(CancellationToken ct = default)
		{
			Interlocked.Increment(ref StaleActivityClears);
			return Task.CompletedTask;
		}
	}

	private sealed class NullNotifier : IRealtimeNotifier
	{
		public Task RunOutputAsync(Guid runId, string chunk) => Task.CompletedTask;
		public Task RunChangedAsync(Run run) => Task.CompletedTask;
		public Task RepositoryChangedAsync(RepositoryStatus status) => Task.CompletedTask;
		public Task RepositoryStatusChangedAsync(RepositoryStatus status) => Task.CompletedTask;
		public Task DraftChangedAsync(Draft draft) => Task.CompletedTask;
	}
}
