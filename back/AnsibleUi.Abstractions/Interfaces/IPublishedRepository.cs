using AnsibleUi.Abstractions.Models;

namespace AnsibleUi.Abstractions.Interfaces;

public interface IPublishedRepository
{
	Task<RepositoryStatus> GetStatusAsync(CancellationToken ct = default);
	Task<RepositorySnapshot> GetSnapshotAsync(CancellationToken ct = default);
	Task<Inventory> GetInventoryAsync(CancellationToken ct = default);
	Task<RepositoryStatus> SynchronizeAsync(CancellationToken ct = default);
	Task<PendingRevision?> GetPendingRevisionAsync(CancellationToken ct = default);
	/// <summary>Stores a proof for the Rebond, which alone decides.</summary>
	Task<RepositoryStatus> SubmitProofAsync(RevisionProof proof, CancellationToken ct = default);
	Task<string?> GetHostVarsAsync(string host, CancellationToken ct = default);
}
