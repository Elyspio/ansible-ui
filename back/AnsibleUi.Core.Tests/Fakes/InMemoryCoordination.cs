using System.Collections.Concurrent;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;

namespace AnsibleUi.Core.Tests.Fakes;

/// <summary>Locks shared by every service built on the same instance: one instance stands for MongoDB.</summary>
public sealed class InMemoryDistributedLock : IDistributedLock
{
	private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
	private readonly ConcurrentDictionary<string, Lease> _holders = new();

	public int Acquisitions;

	public bool IsHeld(string name) => _holders.ContainsKey(name);

	public async Task<IDistributedLease?> TryAcquireAsync(string name, TimeSpan wait, CancellationToken ct = default)
	{
		var semaphore = _locks.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
		if (!await semaphore.WaitAsync(wait, ct)) return null;
		Interlocked.Increment(ref Acquisitions);
		var lease = new Lease(this, name, semaphore);
		_holders[name] = lease;
		return lease;
	}

	/// <summary>Simulates a holder that could not renew in time: its lease is lost and the lock free.</summary>
	public void Expire(string name)
	{
		if (_holders.TryRemove(name, out var lease)) lease.Expire();
	}

	private sealed class Lease(InMemoryDistributedLock owner, string name, SemaphoreSlim semaphore) : IDistributedLease
	{
		private readonly CancellationTokenSource _lost = new();
		private int _released;

		public CancellationToken Lost => _lost.Token;

		public void Expire()
		{
			if (Interlocked.Exchange(ref _released, 1) == 1) return;
			_lost.Cancel();
			semaphore.Release();
		}

		public ValueTask DisposeAsync()
		{
			if (Interlocked.Exchange(ref _released, 1) == 1) return ValueTask.CompletedTask;
			owner._holders.TryRemove(new KeyValuePair<string, Lease>(name, this));
			semaphore.Release();
			return ValueTask.CompletedTask;
		}
	}
}

public sealed class InMemoryRepositoryStateStore : IRepositoryStateStore
{
	private readonly Lock _lock = new();
	private RepositoryStatus _status = RepositoryStatus.Initial;
	private RepositorySnapshot? _snapshot;

	public Task<RepositoryStatus> GetStatusAsync(CancellationToken ct = default)
	{
		lock (_lock) return Task.FromResult(_status);
	}

	public Task<RepositoryStatus> UpdateStatusAsync(Func<RepositoryStatus, RepositoryStatus> update, CancellationToken ct = default)
	{
		lock (_lock) return Task.FromResult(_status = update(_status));
	}

	public Task<string?> GetSnapshotRevisionAsync(CancellationToken ct = default)
	{
		lock (_lock) return Task.FromResult(_snapshot?.Revision);
	}

	public Task<RepositorySnapshot?> GetSnapshotAsync(CancellationToken ct = default)
	{
		lock (_lock) return Task.FromResult(_snapshot);
	}

	public Task SaveSnapshotAsync(RepositorySnapshot snapshot, CancellationToken ct = default)
	{
		lock (_lock) _snapshot = snapshot;
		return Task.CompletedTask;
	}
}

/// <summary>Run collection shared by replicas; conditional updates are atomic like their MongoDB counterparts.</summary>
public sealed class InMemoryRunRepository : IRunRepository
{
	private readonly Lock _lock = new();
	private readonly List<Run> _runs = [];

	public IReadOnlyList<Run> Runs
	{
		get
		{
			lock (_lock) return _runs.ToList();
		}
	}

	public Task InsertAsync(Run run, CancellationToken ct = default)
	{
		lock (_lock) _runs.Add(run);
		return Task.CompletedTask;
	}

	public Task<Run?> GetAsync(Guid id, CancellationToken ct = default)
	{
		lock (_lock) return Task.FromResult(_runs.FirstOrDefault(r => r.Id == id));
	}

	public Task<IReadOnlyList<Run>> ListAsync(int skip, int take, CancellationToken ct = default)
	{
		lock (_lock) return Task.FromResult<IReadOnlyList<Run>>(_runs.OrderByDescending(r => r.CreatedAt).Skip(skip).Take(take).ToList());
	}

	public Task SetStatusAsync(Guid id, RunStatus status, DateTime? startedAt = null, DateTime? finishedAt = null, int? exitCode = null, CancellationToken ct = default)
	{
		lock (_lock)
		{
			var run = _runs.Single(r => r.Id == id);
			run.Status = status;
			run.StartedAt = startedAt ?? run.StartedAt;
			run.FinishedAt = finishedAt ?? run.FinishedAt;
			run.ExitCode = exitCode ?? run.ExitCode;
		}
		return Task.CompletedTask;
	}

	public Task AppendOutputAsync(Guid id, string chunk, CancellationToken ct = default)
	{
		lock (_lock) _runs.Single(r => r.Id == id).Output.Add(chunk);
		return Task.CompletedTask;
	}

	public Task SetRecapAsync(Guid id, IReadOnlyList<HostRecap> recap, CancellationToken ct = default)
	{
		lock (_lock) _runs.Single(r => r.Id == id).Recap = recap.ToList();
		return Task.CompletedTask;
	}

	public Task<bool> HasPendingAsync(CancellationToken ct = default)
	{
		lock (_lock) return Task.FromResult(_runs.Any(r => r.Status is RunStatus.Queued or RunStatus.Running));
	}

	public Task<Run?> ClaimNextQueuedAsync(DateTime startedAt, CancellationToken ct = default)
	{
		lock (_lock)
		{
			var run = _runs.Where(r => r.Status == RunStatus.Queued).OrderBy(r => r.CreatedAt).FirstOrDefault();
			if (run is null) return Task.FromResult<Run?>(null);
			run.Status = RunStatus.Running;
			run.StartedAt = startedAt;
			return Task.FromResult<Run?>(Copy(run));
		}
	}

	public Task<bool> CancelQueuedAsync(Guid id, DateTime finishedAt, CancellationToken ct = default)
	{
		lock (_lock)
		{
			var run = _runs.FirstOrDefault(r => r.Id == id && r.Status == RunStatus.Queued);
			if (run is null) return Task.FromResult(false);
			run.Status = RunStatus.Canceled;
			run.FinishedAt = finishedAt;
			return Task.FromResult(true);
		}
	}

	public Task<bool> RequestCancelAsync(Guid id, CancellationToken ct = default)
	{
		lock (_lock)
		{
			var run = _runs.FirstOrDefault(r => r.Id == id && r.Status == RunStatus.Running);
			if (run is null) return Task.FromResult(false);
			run.CancelRequested = true;
			return Task.FromResult(true);
		}
	}

	public Task<bool> IsCancelRequestedAsync(Guid id, CancellationToken ct = default)
	{
		lock (_lock) return Task.FromResult(_runs.Any(r => r.Id == id && r.CancelRequested));
	}

	public Task<IReadOnlyList<Run>> InterruptRunningAsync(string message, DateTime finishedAt, CancellationToken ct = default)
	{
		lock (_lock)
		{
			var running = _runs.Where(r => r.Status == RunStatus.Running).ToList();
			foreach (var run in running)
			{
				run.Status = RunStatus.Interrupted;
				run.FinishedAt = finishedAt;
				run.Output.Add(message);
			}
			return Task.FromResult<IReadOnlyList<Run>>(running.Select(Copy).ToList());
		}
	}

	/// <summary>Executors work on their own copy, like a document read from MongoDB.</summary>
	private static Run Copy(Run run) => new()
	{
		Id = run.Id,
		Playbook = run.Playbook,
		Options = run.Options,
		Draft = run.Draft,
		RequestedBy = run.RequestedBy,
		CreatedAt = run.CreatedAt,
		Status = run.Status,
		StartedAt = run.StartedAt,
		FinishedAt = run.FinishedAt,
		ExitCode = run.ExitCode,
		CancelRequested = run.CancelRequested
	};
}
