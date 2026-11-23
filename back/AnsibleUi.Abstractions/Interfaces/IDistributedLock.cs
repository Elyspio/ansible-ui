namespace AnsibleUi.Abstractions.Interfaces;

/// <summary>
///     Named mutual exclusion shared by every API replica. A lease expires unless its holder keeps
///     renewing it, so a replica that dies without releasing it only blocks the others until expiry.
/// </summary>
public interface IDistributedLock
{
	/// <summary>
	///     Waits up to <paramref name="wait" /> (<see cref="Timeout.InfiniteTimeSpan" />: until
	///     <paramref name="ct" /> fires) for the lock; null when another holder kept it meanwhile.
	/// </summary>
	Task<IDistributedLease?> TryAcquireAsync(string name, TimeSpan wait, CancellationToken ct = default);
}

/// <summary>A held lock; disposing it releases the lock.</summary>
public interface IDistributedLease : IAsyncDisposable
{
	/// <summary>
	///     Fires when the lease could not be renewed before it expired: another replica may hold the
	///     lock now, so whatever the lease protects must stop.
	/// </summary>
	CancellationToken Lost { get; }
}

public static class DistributedLockExtensions
{
	/// <summary>Waits until the lock is acquired or <paramref name="ct" /> fires.</summary>
	public static async Task<IDistributedLease> AcquireAsync(this IDistributedLock locks, string name, CancellationToken ct = default)
	{
		return await locks.TryAcquireAsync(name, Timeout.InfiniteTimeSpan, ct)
		       ?? throw new InvalidOperationException($"Lock '{name}' could not be acquired");
	}
}

/// <summary>Names of the locks shared by API replicas.</summary>
public static class LockNames
{
	/// <summary>Working tree and index of the authoritative clone on Rebond.</summary>
	public const string Repository = "repository";

	/// <summary>Refs and index of the Brouillon bare clone on Rebond.</summary>
	public const string Drafts = "drafts";

	/// <summary>Held by the replica executing Runs: at most one Run executes at a time.</summary>
	public const string RunExecutor = "run-executor";

	/// <summary>Leader of the Révision distante probe.</summary>
	public const string RepositoryWatch = "leader:repository-watch";

	/// <summary>Leader of the Brouillon watch.</summary>
	public const string DraftWatch = "leader:draft-watch";
}
