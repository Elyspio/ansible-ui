using AnsibleUi.Abstractions.Models;

namespace AnsibleUi.Abstractions.Interfaces;

public interface IRunRepository
{
	/// <summary>False when a Run with this id already exists.</summary>
	Task<bool> InsertAsync(Run run, CancellationToken ct = default);

	/// <summary>Full run, output included.</summary>
	Task<Run?> GetAsync(Guid id, CancellationToken ct = default);

	/// <summary>History page, newest first, without output (kept light for lists).</summary>
	Task<IReadOnlyList<Run>> ListAsync(int skip, int take, CancellationToken ct = default);

	Task SetStatusAsync(Guid id, RunStatus status, DateTime? startedAt = null, DateTime? finishedAt = null, int? exitCode = null, CancellationToken ct = default);

	Task AppendOutputAsync(Guid id, string chunk, CancellationToken ct = default);

	Task SetRecapAsync(Guid id, IReadOnlyList<HostRecap> recap, CancellationToken ct = default);

	/// <summary>Whether any Run is Queued or Running, i.e. whether the Run executor has anything to do.</summary>
	Task<bool> HasPendingAsync(CancellationToken ct = default);

	/// <summary>Atomically moves the oldest Queued Run to Running; null when none is queued.</summary>
	Task<Run?> ClaimNextQueuedAsync(DateTime startedAt, CancellationToken ct = default);

	/// <summary>Atomically moves a Queued Run to Canceled; false when it is not Queued (anymore).</summary>
	Task<bool> CancelQueuedAsync(Guid id, DateTime finishedAt, CancellationToken ct = default);

	/// <summary>Flags a Running Run for cancellation by whichever replica executes it; false when it is not Running.</summary>
	Task<bool> RequestCancelAsync(Guid id, CancellationToken ct = default);

	Task<bool> IsCancelRequestedAsync(Guid id, CancellationToken ct = default);

	/// <summary>
	///     Runs left Running by an executor that no longer holds the Run executor lock: their real
	///     outcome is unknown. Marks them Interrupted, appends <paramref name="message" /> and returns them.
	/// </summary>
	Task<IReadOnlyList<Run>> InterruptRunningAsync(string message, DateTime finishedAt, CancellationToken ct = default);
}
