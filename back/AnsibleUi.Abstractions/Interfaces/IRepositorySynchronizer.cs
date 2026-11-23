using AnsibleUi.Abstractions.Models;

namespace AnsibleUi.Abstractions.Interfaces;

public interface IRepositorySynchronizer
{
	Task<RepositoryStatus> GetStatusAsync(CancellationToken ct = default);
	Task<RepositorySnapshot> GetSnapshotAsync(CancellationToken ct = default);
	Task<Inventory> GetInventoryAsync(CancellationToken ct = default);
	Task<RepositoryStatus> SynchronizeAsync(CancellationToken ct = default);
	Task<string?> GetHostVarsAsync(string host, CancellationToken ct = default);
	Task<int> ExecutePlaybookAsync(
		string playbook,
		RunOptions options,
		string? workingDirectory,
		Func<string, Task> onOutput,
		CancellationToken ct);

	/// <summary>
	///     Clears the Run activity flag left by an executor that died mid-Run. Only the holder of the
	///     Run executor lock calls it, when no Playbook can be running.
	/// </summary>
	Task ClearStaleRunActivityAsync(CancellationToken ct = default);
}
