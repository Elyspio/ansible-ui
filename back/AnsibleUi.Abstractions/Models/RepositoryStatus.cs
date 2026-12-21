namespace AnsibleUi.Abstractions.Models;

public sealed record RepositoryStatus(
	string? Revision,
	string? RemoteRevision,
	DateTimeOffset? LastCheckedAt,
	DateTimeOffset? LastSynchronizedAt,
	bool IsSynchronizing,
	bool IsRunningPlaybook,
	bool IsDegraded,
	string? Error,
	DateTime? LastHeartbeatAt = null)
{
	public static RepositoryStatus Initial { get; } = new(null, null, null, null, false, false, false, null);
}
