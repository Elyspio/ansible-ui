using AnsibleUi.Abstractions.Exceptions;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using Microsoft.Extensions.Logging;

namespace AnsibleUi.Core.Services;

/// <summary>
///     Owner of the published repository state. Status and snapshot live in
///     <see cref="IRepositoryStateStore" /> so every API replica serves the same ones; the authoritative
///     clone on Rebond is only touched under the <see cref="LockNames.Repository" /> lock, shared by all
///     replicas. Each replica keeps a local copy of the snapshot and of the facts, keyed by revision.
/// </summary>
public sealed class RepositorySynchronizer(
	IGitRepository gitRepository,
	IRepositoryFiles files,
	IAnsibleRebond ansibleRebond,
	IRepositoryStateStore state,
	IDistributedLock locks,
	IRealtimeNotifier notifier,
	ILogger<RepositorySynchronizer> logger) : IRepositorySynchronizer
{
	private readonly Lock _syncTaskLock = new();
	private readonly SemaphoreSlim _inventoryFactsLock = new(1, 1);
	private RepositorySnapshot? _snapshot;
	private FactsCache? _factsCache;
	private Task<RepositoryStatus>? _syncTask;
	private bool _cloneVerified;

	public Task<RepositoryStatus> GetStatusAsync(CancellationToken ct = default) => state.GetStatusAsync(ct);

	public async Task<RepositorySnapshot> GetSnapshotAsync(CancellationToken ct = default)
	{
		if (await LoadPublishedSnapshotAsync(ct) is { } published)
			return published;

		await SynchronizeAsync(ct);
		return await LoadPublishedSnapshotAsync(ct) ?? throw new InvalidOperationException(
			$"The Ansible repository is unavailable: {(await GetStatusAsync(ct)).Error}");
	}

	public async Task<Inventory> GetInventoryAsync(CancellationToken ct = default)
	{
		var snapshot = await GetSnapshotAsync(ct);
		if (FreshFacts(snapshot.Revision) is { } fresh) return fresh;

		// Never queue behind another probe or a running playbook (on any replica): the inventory
		// must stay responsive while a run holds the repository. Degrade to the last facts for this
		// revision (whatever their age) or to the structure-only inventory instead of blocking.
		if (!await _inventoryFactsLock.WaitAsync(TimeSpan.Zero, ct))
			return StaleFactsOrStructure(snapshot);
		try
		{
			if (FreshFacts(snapshot.Revision) is { } refreshed) return refreshed;

			var lease = await locks.TryAcquireAsync(LockNames.Repository, TimeSpan.Zero, ct);
			if (lease is null)
				return StaleFactsOrStructure(snapshot);
			await using (lease)
			{
				// A lost lease means another replica may reset the clone mid-probe: drop the results.
				using var held = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Lost);
				IReadOnlyList<InventoryHostFacts> facts;
				try
				{
					facts = await ansibleRebond.GetInventoryHostFactsAsync(held.Token);
				}
				catch (OperationCanceledException) when (lease.Lost.IsCancellationRequested && !ct.IsCancellationRequested)
				{
					return StaleFactsOrStructure(snapshot);
				}
				if (lease.Lost.IsCancellationRequested) return StaleFactsOrStructure(snapshot);
				var checkedAt = DateTimeOffset.UtcNow;
				var byHost = facts.ToDictionary(fact => fact.Name, StringComparer.Ordinal);
				var hosts = snapshot.Inventory.Hosts.Select(host =>
				{
					var groups = snapshot.Inventory.Groups
						.Where(group => group.Hosts.Contains(host.Name, StringComparer.Ordinal))
						.Select(group => group.Name)
						.OrderBy(name => name, StringComparer.Ordinal)
						.ToList();
					if (!byHost.TryGetValue(host.Name, out var fact))
						return host with
						{
							Groups = groups,
							Error = "Fact probe returned no result for this host.",
							LastChecked = checkedAt,
						};
					return host with
					{
						Groups = groups,
						Status = fact.Status,
						Error = fact.Error,
						Ip = fact.Ip,
						Os = fact.Os,
						OsFamily = fact.OsFamily,
						Uptime = fact.Uptime,
						LastChecked = checkedAt,
					};
				}).ToList();
				var cache = new FactsCache(
					new Inventory(snapshot.Inventory.Groups, hosts),
					snapshot.Revision,
					checkedAt.AddSeconds(FactsTtlSeconds));
				_factsCache = cache;
				return cache.Inventory;
			}
		}
		finally
		{
			_inventoryFactsLock.Release();
		}
	}

	public async Task<RepositoryStatus> SynchronizeAsync(CancellationToken ct = default)
	{
		Task<RepositoryStatus> task;
		lock (_syncTaskLock)
		{
			if (_syncTask is null || _syncTask.IsCompleted)
				_syncTask = SynchronizeCoreAsync();
			task = _syncTask;
		}

		return await task.WaitAsync(ct);
	}

	public async Task<string?> GetHostVarsAsync(string host, CancellationToken ct = default)
	{
		if (host is "" or "." or ".." || host.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
			throw HttpException.BadRequest("Invalid host name");

		// Read the immutable published blob, even while a Run holds the working tree.
		var snapshot = await GetSnapshotAsync(ct);
		try
		{
			var file = await files.ReadFileAsync(snapshot.Revision, $"inventory/host_vars/{host}/vars.yml", ct);
			return file.Content ?? throw HttpException.BadGateway("Host variables are binary or too large to display.");
		}
		catch (HttpException e) when (e.StatusCode == 404)
		{
			return null;
		}
	}

	public async Task<int> ExecutePlaybookAsync(
		string playbook,
		RunOptions options,
		string? workingDirectory,
		Func<string, Task> onOutput,
		CancellationToken ct)
	{
		await using var lease = await locks.AcquireAsync(LockNames.Repository, ct);
		// Losing the lease means another replica may reset the clone under the Playbook: stop it.
		using var held = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Lost);
		try
		{
			await UpdateStatusAsync(status => status with { IsRunningPlaybook = true });
			try
			{
				var remoteRevision = await gitRepository.GetRemoteRevisionAsync(held.Token);
				await RefreshSnapshotUnderLockAsync(remoteRevision, checkRemote: true, held.Token);
				await UpdateStatusAsync(status => status with
				{
					LastCheckedAt = DateTimeOffset.UtcNow,
					IsDegraded = false,
					Error = null
				});
			}
			catch (Exception e) when (e is not OperationCanceledException)
			{
				await UpdateStatusAsync(status => status with
				{
					LastCheckedAt = DateTimeOffset.UtcNow,
					IsDegraded = true,
					Error = e.Message
				});
				throw;
			}
			return await ansibleRebond.ExecutePlaybookAsync(playbook, options, workingDirectory, onOutput, held.Token);
		}
		catch (OperationCanceledException) when (lease.Lost.IsCancellationRequested && !ct.IsCancellationRequested)
		{
			throw new InvalidOperationException("Lost the repository lock while running; the Playbook was stopped");
		}
		finally
		{
			await UpdateStatusAsync(status => status with { IsRunningPlaybook = false });
		}
	}

	public async Task ClearStaleRunActivityAsync(CancellationToken ct = default)
	{
		if (!(await state.GetStatusAsync(ct)).IsRunningPlaybook) return;
		await UpdateStatusAsync(status => status with { IsRunningPlaybook = false });
	}

	private async Task<RepositoryStatus> SynchronizeCoreAsync()
	{
		await UpdateStatusAsync(status => status with { IsSynchronizing = true, Error = null });
		try
		{
			var remoteRevision = await gitRepository.GetRemoteRevisionAsync();
			await UpdateStatusAsync(status => status with
			{
				RemoteRevision = remoteRevision,
				LastCheckedAt = DateTimeOffset.UtcNow
			}, notify: false);

			// The published revision outlives the clone (Rebond reprovisioned, path changed): this
			// replica checks the clone once before trusting it.
			if (await state.GetSnapshotRevisionAsync() != remoteRevision || !_cloneVerified)
			{
				await using var lease = await locks.AcquireAsync(LockNames.Repository);
				// Another replica, or a Run, may have published it while this one waited.
				if (await state.GetSnapshotRevisionAsync() != remoteRevision)
					await RefreshSnapshotUnderLockAsync(remoteRevision, checkRemote: false, lease.Lost);
				else if (!_cloneVerified)
					await RefreshSnapshotUnderLockAsync(remoteRevision, checkRemote: true, lease.Lost);
				_cloneVerified = true;
			}

			return await UpdateStatusAsync(status => status with { IsSynchronizing = false, IsDegraded = false, Error = null });
		}
		catch (Exception e)
		{
			logger.LogError(e, "Failed to synchronize the Ansible repository");
			return await UpdateStatusAsync(status => status with
			{
				LastCheckedAt = DateTimeOffset.UtcNow,
				IsSynchronizing = false,
				IsDegraded = true,
				Error = e.Message
			});
		}
	}

	/// <param name="checkRemote">Also repairs tracked changes and a wrong origin or branch (before a Run).</param>
	private async Task RefreshSnapshotUnderLockAsync(string remoteRevision, bool checkRemote, CancellationToken ct)
	{
		var publishedRevision = await state.GetSnapshotRevisionAsync(ct);
		// Configuration first: a missing clone has none, and inspecting its working tree would fail.
		var mustReconcile = checkRemote &&
			(!await gitRepository.HasExpectedConfigurationAsync(ct) ||
			 await gitRepository.HasTrackedChangesAsync(ct));
		var synchronized = publishedRevision != remoteRevision || mustReconcile;
		if (synchronized)
			await gitRepository.SynchronizeAsync(ct);

		var localRevision = await gitRepository.GetLocalRevisionAsync(ct);
		if (!string.Equals(localRevision, remoteRevision, StringComparison.Ordinal))
			throw new InvalidOperationException(
				$"Local revision '{localRevision}' does not match remote revision '{remoteRevision}'");

		var playbooks = await ansibleRebond.ListPlaybooksAsync(ct);
		var inventory = await ansibleRebond.GetInventoryAsync(ct);
		var snapshot = new RepositorySnapshot(localRevision, playbooks, inventory);
		await state.SaveSnapshotAsync(snapshot, ct);
		_snapshot = snapshot;
		_factsCache = null;
		var status = await UpdateStatusAsync(status => status with
		{
			Revision = localRevision,
			RemoteRevision = remoteRevision,
			LastSynchronizedAt = synchronized ? DateTimeOffset.UtcNow : status.LastSynchronizedAt
		}, notify: false);

		if (publishedRevision != localRevision)
			await notifier.RepositoryChangedAsync(status);
	}

	/// <summary>Published snapshot; read from the store again only once another revision was published.</summary>
	private async Task<RepositorySnapshot?> LoadPublishedSnapshotAsync(CancellationToken ct)
	{
		var revision = await state.GetSnapshotRevisionAsync(ct);
		if (revision is null) return null;
		var cached = _snapshot;
		if (cached?.Revision == revision) return cached;
		var published = await state.GetSnapshotAsync(ct);
		if (published is not null) _snapshot = published;
		return published;
	}

	/// <summary>Status writes are never canceled half-way: a stale IsRunningPlaybook would outlive the Run.</summary>
	private async Task<RepositoryStatus> UpdateStatusAsync(Func<RepositoryStatus, RepositoryStatus> update, bool notify = true)
	{
		var status = await state.UpdateStatusAsync(update, CancellationToken.None);
		if (!notify) return status;
		try
		{
			await notifier.RepositoryStatusChangedAsync(status);
		}
		catch (Exception e)
		{
			logger.LogWarning(e, "Failed to publish repository status");
		}
		return status;
	}

	private Inventory? FreshFacts(string revision)
	{
		// Single reference read: a concurrent writer can never expose a torn revision/expiry.
		var cache = _factsCache;
		return cache is not null && cache.Revision == revision && cache.ExpiresAt > DateTimeOffset.UtcNow
			? cache.Inventory
			: null;
	}

	private Inventory StaleFactsOrStructure(RepositorySnapshot snapshot)
	{
		var cache = _factsCache;
		return cache is not null && cache.Revision == snapshot.Revision ? cache.Inventory : snapshot.Inventory;
	}

	private const int FactsTtlSeconds = 60;

	/// <summary>Facts-enriched inventory for one repository revision, valid until <paramref name="ExpiresAt"/>.</summary>
	private sealed record FactsCache(Inventory Inventory, string Revision, DateTimeOffset ExpiresAt);
}
