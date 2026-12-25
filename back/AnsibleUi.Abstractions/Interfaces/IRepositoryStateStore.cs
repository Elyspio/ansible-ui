using AnsibleUi.Abstractions.Models;

namespace AnsibleUi.Abstractions.Interfaces;

/// <summary>
///     Published repository state shared by every API replica: one Rebond, one authoritative clone,
///     so one status and one snapshot, whichever replica synchronized it.
/// </summary>
public interface IRepositoryStateStore
{
	Task<RepositoryStatus> GetStatusAsync(CancellationToken ct = default);

	/// <summary>Applies <paramref name="update" /> atomically, retrying on concurrent writes; returns the stored status.</summary>
	Task<RepositoryStatus> UpdateStatusAsync(Func<RepositoryStatus, RepositoryStatus> update, CancellationToken ct = default);

	/// <summary>Revision of the published snapshot, cheap enough to check on every request.</summary>
	Task<string?> GetSnapshotRevisionAsync(CancellationToken ct = default);

	Task<RepositorySnapshot?> GetSnapshotAsync(CancellationToken ct = default);

	Task SaveSnapshotAsync(RepositorySnapshot snapshot, CancellationToken ct = default);
}
