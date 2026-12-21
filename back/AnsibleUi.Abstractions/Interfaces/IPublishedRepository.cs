using AnsibleUi.Abstractions.Models;

namespace AnsibleUi.Abstractions.Interfaces;

public interface IPublishedRepository
{
	Task<RepositoryStatus> GetStatusAsync(CancellationToken ct = default);
	Task<RepositorySnapshot> GetSnapshotAsync(CancellationToken ct = default);
	Task<Inventory> GetInventoryAsync(CancellationToken ct = default);
	Task<RepositoryStatus> SynchronizeAsync(CancellationToken ct = default);
	Task<string?> GetHostVarsAsync(string host, CancellationToken ct = default);
}
