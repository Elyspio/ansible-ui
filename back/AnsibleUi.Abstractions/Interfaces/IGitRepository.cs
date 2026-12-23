using AnsibleUi.Abstractions.Models;

namespace AnsibleUi.Abstractions.Interfaces;

public interface IGitRepository
{
	Task<string> GetRemoteRevisionAsync(CancellationToken ct = default);
	Task SynchronizeAsync(CancellationToken ct = default);
	/// <summary>Downloads the remote branch without moving the checkout.</summary>
	Task FetchAsync(CancellationToken ct = default);

	/// <summary>
	///     Compares two downloaded revisions. An empty <paramref name="watchedPaths" /> watches the whole repository.
	///     Null when <paramref name="known" /> is missing, for example after a rewritten history.
	/// </summary>
	Task<RevisionChanges?> CompareAsync(string known, string head, IReadOnlyCollection<string> watchedPaths, CancellationToken ct = default);

	Task<string> GetLocalRevisionAsync(CancellationToken ct = default);
	Task<bool> HasTrackedChangesAsync(CancellationToken ct = default);
	Task<bool> HasExpectedConfigurationAsync(CancellationToken ct = default);
}
