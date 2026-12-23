using AnsibleUi.Abstractions.Models;

namespace AnsibleUi.Abstractions.Interfaces;

public interface IRunnerQueue
{
	/// <param name="pending">Null for workers that cannot describe the revision.</param>
	Task RejectRevisionAsync(PendingRevision? pending, CancellationToken ct);
	Task<bool> HasProofAsync(CancellationToken ct);
	/// <summary>Hands the submitted proof over once.</summary>
	Task<RevisionProof?> TakeProofAsync(CancellationToken ct);
	Task HeartbeatAsync(CancellationToken ct);
	Task PublishAsync(Publication publication, CancellationToken ct);
	Task<(Assignment? Assignment, bool Refresh)> AcquireAsync(CancellationToken ct);
	Task<Run?> ReadAttemptAsync(Progress item, bool withOutput, CancellationToken ct);
	Task<Run?> StartAsync(Progress item, CancellationToken ct);
	Task<Run?> SaveAsync(Progress item, RunStatus? terminal, List<HostRecap>? recap, CancellationToken ct);
}
