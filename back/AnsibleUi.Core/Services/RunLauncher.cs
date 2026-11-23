using System.Collections.Concurrent;
using System.Text;
using AnsibleUi.Abstractions.Exceptions;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AnsibleUi.Core.Services;

/// <summary>
///     The queue, shared by every API replica through <see cref="IRunRepository" />: a single Run
///     executes at a time, on the replica holding the <see cref="LockNames.RunExecutor" /> lock; anything
///     submitted meanwhile waits as Queued. A replica acquiring that lock finds no Run legitimately
///     Running, so it marks Interrupted those left by a dead executor before claiming the next one.
/// </summary>
public sealed class RunLauncher(IServiceProvider services, IDistributedLock locks, ILogger<RunLauncher> logger) : BackgroundService
{
	private const string InterruptedMessage =
		"\n[ansible-ui] Interrupted: the instance executing this Run stopped before it finished.\n";

	private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _active = new();
	private readonly SemaphoreSlim _wake = new(0);

	/// <summary>How often idle replicas look for Runs submitted to another replica or orphaned by a dead one.</summary>
	internal TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);

	/// <summary>How often the executing replica checks for a cancel request received by another replica.</summary>
	internal TimeSpan CancelPollInterval { get; init; } = TimeSpan.FromSeconds(1);

	/// <param name="draft">Run de brouillon source; null runs the Révision distante.</param>
	public async Task<Run> SubmitAsync(string playbook, RunOptions options, string requestedBy, DraftRunSource? draft = null, CancellationToken ct = default)
	{
		var run = new Run { Playbook = playbook, Options = options, RequestedBy = requestedBy, Draft = draft };

		using var scope = services.CreateScope();
		await scope.ServiceProvider.GetRequiredService<IRunRepository>().InsertAsync(run, ct);
		await scope.ServiceProvider.GetRequiredService<IRealtimeNotifier>().RunChangedAsync(run);

		Wake();
		return run;
	}

	public async Task CancelAsync(Guid id, CancellationToken ct = default)
	{
		// Running here: interrupt the remote process; the execution loop then finalizes as Canceled.
		if (_active.TryGetValue(id, out var cts))
		{
			await cts.CancelAsync();
			return;
		}

		using var scope = services.CreateScope();
		var repository = scope.ServiceProvider.GetRequiredService<IRunRepository>();

		// Queued: mark Canceled now; conditional, so it never races the executor claiming it.
		if (await repository.CancelQueuedAsync(id, DateTime.UtcNow, ct))
		{
			if (await repository.GetAsync(id, ct) is { } canceled)
				await scope.ServiceProvider.GetRequiredService<IRealtimeNotifier>().RunChangedAsync(canceled);
			return;
		}

		// Running on another replica: it picks the request up within CancelPollInterval.
		if (await repository.RequestCancelAsync(id, ct))
			return;

		var run = await repository.GetAsync(id, ct) ?? throw HttpException.NotFound($"Run {id} not found");
		throw HttpException.Conflict($"Run {id} is {run.Status}; only Queued or Running runs can be canceled");
	}

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		while (!stoppingToken.IsCancellationRequested)
		{
			try
			{
				await DispatchAsync(stoppingToken);
				await _wake.WaitAsync(PollInterval, stoppingToken);
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				return;
			}
			catch (Exception e)
			{
				logger.LogError(e, "Run dispatch failed");
				try
				{
					await Task.Delay(PollInterval, stoppingToken);
				}
				catch (OperationCanceledException)
				{
					return;
				}
			}
		}
	}

	private void Wake()
	{
		if (_wake.CurrentCount == 0) _wake.Release();
	}

	/// <summary>Executes queued Runs while this replica holds the executor lock; returns at once otherwise.</summary>
	private async Task DispatchAsync(CancellationToken stoppingToken)
	{
		using var scope = services.CreateScope();
		var repository = scope.ServiceProvider.GetRequiredService<IRunRepository>();
		if (!await repository.HasPendingAsync(stoppingToken)) return;

		var lease = await locks.TryAcquireAsync(LockNames.RunExecutor, TimeSpan.Zero, stoppingToken);
		if (lease is null) return; // another replica executes
		await using (lease)
		{
			// Once the lease is lost another replica executes: recovering or claiming would race it.
			using var held = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lease.Lost);
			try
			{
				await RecoverAsync(scope.ServiceProvider, held.Token);
				while (!held.IsCancellationRequested &&
				       await repository.ClaimNextQueuedAsync(DateTime.UtcNow, held.Token) is { } run)
					await ExecuteRunAsync(run, scope.ServiceProvider, lease.Lost, stoppingToken);
			}
			catch (OperationCanceledException) when (lease.Lost.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
			{
				logger.LogWarning("Run executor lock lost; another replica takes over");
			}
		}
	}

	/// <summary>Holding the executor lock, any Running Run belongs to an executor that died or lost the lock.</summary>
	private async Task RecoverAsync(IServiceProvider scoped, CancellationToken ct)
	{
		var interrupted = await scoped.GetRequiredService<IRunRepository>()
			.InterruptRunningAsync(InterruptedMessage, DateTime.UtcNow, ct);
		if (interrupted.Count > 0)
		{
			logger.LogWarning("{Count} run(s) of a stopped executor marked Interrupted", interrupted.Count);
			var notifier = scoped.GetRequiredService<IRealtimeNotifier>();
			foreach (var run in interrupted) await notifier.RunChangedAsync(run);
		}

		// No Run executes now: a Run activity flag and every Run worktree are leftovers.
		await scoped.GetRequiredService<IRepositorySynchronizer>().ClearStaleRunActivityAsync(ct);
		try
		{
			await scoped.GetRequiredService<DraftService>().CleanupRunsAsync(ct);
		}
		catch (Exception e) when (e is not OperationCanceledException)
		{
			logger.LogWarning(e, "Could not remove stale Run worktrees");
		}
	}

	private async Task ExecuteRunAsync(Run run, IServiceProvider scoped, CancellationToken executorLost, CancellationToken stoppingToken)
	{
		var repository = scoped.GetRequiredService<IRunRepository>();
		var notifier = scoped.GetRequiredService<IRealtimeNotifier>();
		var synchronizer = scoped.GetRequiredService<IRepositorySynchronizer>();

		using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, executorLost);
		_active[run.Id] = cts;
		using var watching = new CancellationTokenSource();
		var cancelWatch = WatchCancelRequestAsync(run.Id, repository, cts, watching.Token);

		await notifier.RunChangedAsync(run);

		var buffer = new StringBuilder();
		async Task AppendAsync(string chunk)
		{
			buffer.Append(chunk);
			await repository.AppendOutputAsync(run.Id, chunk, CancellationToken.None);
			await notifier.RunOutputAsync(run.Id, chunk);
		}

		try
		{
			// A Run de brouillon executes its frozen commit from a dedicated detached worktree.
			var workingDirectory = run.Draft is { } source
				? await scoped.GetRequiredService<DraftService>().PrepareRunAsync(run.Id, source, cts.Token)
				: null;
			var exitCode = await synchronizer.ExecutePlaybookAsync(run.Playbook, run.Options, workingDirectory, AppendAsync, cts.Token);

			run.Status = exitCode == 0 ? RunStatus.Succeeded : RunStatus.Failed;
			run.ExitCode = exitCode;
		}
		catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
		{
			// Shutdown mid-run (pod evicted, node drained): the remote process was interrupted.
			await AppendAsync(InterruptedMessage);
			run.Status = RunStatus.Interrupted;
		}
		catch (OperationCanceledException) when (executorLost.IsCancellationRequested)
		{
			await AppendAsync("\n[ansible-ui] Lost the Run executor lock; the Run was stopped.\n");
			run.Status = RunStatus.Failed;
		}
		catch (OperationCanceledException) when (cts.IsCancellationRequested)
		{
			run.Status = RunStatus.Canceled;
		}
		catch (Exception e)
		{
			// Preparation failures too (SSH unreachable, git pull failed): Failed, reason in the log.
			logger.LogError(e, "Run {RunId} failed outside ansible-playbook", run.Id);
			await AppendAsync($"\n[ansible-ui] {e.Message}\n");
			run.Status = RunStatus.Failed;
		}
		finally
		{
			_active.TryRemove(run.Id, out _);
			await watching.CancelAsync();
			await cancelWatch;
			if (run.Draft is not null) await CleanupDraftRunAsync(run.Id, scoped);
		}

		run.FinishedAt = DateTime.UtcNow;
		run.Recap = RecapParser.Parse(buffer.ToString()).ToList();
		await repository.SetRecapAsync(run.Id, run.Recap, CancellationToken.None);
		await repository.SetStatusAsync(run.Id, run.Status, finishedAt: run.FinishedAt, exitCode: run.ExitCode, ct: CancellationToken.None);
		await notifier.RunChangedAsync(run);
	}

	/// <summary>Relays a cancel request persisted by another replica to the local execution.</summary>
	private async Task WatchCancelRequestAsync(Guid runId, IRunRepository repository, CancellationTokenSource run, CancellationToken ct)
	{
		while (!ct.IsCancellationRequested)
		{
			try
			{
				await Task.Delay(CancelPollInterval, ct);
				if (!await repository.IsCancelRequestedAsync(runId, ct)) continue;
				await run.CancelAsync();
				return;
			}
			catch (OperationCanceledException) when (ct.IsCancellationRequested)
			{
				return;
			}
			catch (Exception e)
			{
				logger.LogWarning(e, "Could not check cancel request of Run {RunId}", runId);
			}
		}
	}

	private async Task CleanupDraftRunAsync(Guid runId, IServiceProvider scoped)
	{
		try
		{
			await scoped.GetRequiredService<DraftService>().CleanupRunAsync(runId);
		}
		catch (Exception e)
		{
			logger.LogWarning(e, "Could not remove the worktree of Run {RunId}", runId);
		}
	}
}
