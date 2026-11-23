using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using AnsibleUi.Sockets.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace AnsibleUi.Sockets;

/// <summary>
///     Best effort: REST stays the source of truth, so a failed broadcast (Redis backplane unreachable)
///     is logged and never fails the Run or the synchronization that triggered it.
/// </summary>
public sealed class RealtimeNotifier(IHubContext<RunHub> hub, ILogger<RealtimeNotifier> logger) : IRealtimeNotifier
{
	public Task RunOutputAsync(Guid runId, string chunk)
	{
		return SendAsync("runOutput", hub.Clients.Group(RunHub.GroupName(runId)), runId, chunk);
	}

	public Task RunChangedAsync(Run run)
	{
		return SendAsync("runChanged", hub.Clients.All, new
		{
			id = run.Id,
			playbook = run.Playbook,
			options = run.Options,
			draft = run.Draft,
			status = run.Status.ToString(),
			requestedBy = run.RequestedBy,
			createdAt = run.CreatedAt,
			startedAt = run.StartedAt,
			finishedAt = run.FinishedAt,
			exitCode = run.ExitCode,
			recap = run.Recap
		});
	}

	public Task RepositoryChangedAsync(RepositoryStatus status)
	{
		return SendAsync("repositoryChanged", hub.Clients.All, status);
	}

	public Task RepositoryStatusChangedAsync(RepositoryStatus status)
	{
		return SendAsync("repositoryStatusChanged", hub.Clients.All, status);
	}

	public Task DraftChangedAsync(Draft draft)
	{
		return SendAsync("draftChanged", hub.Clients.All, new
		{
			id = draft.Id,
			title = draft.Title,
			branch = draft.Branch,
			baseRevision = draft.BaseRevision,
			headRevision = draft.HeadRevision,
			createdBy = draft.CreatedBy,
			createdAt = draft.CreatedAt,
			updatedAt = draft.UpdatedAt,
			status = draft.Status.ToString(),
			closedAt = draft.ClosedAt,
			pullRequestNumber = draft.PullRequestNumber,
			pullRequestUrl = draft.PullRequestUrl
		});
	}

	private async Task SendAsync(string method, IClientProxy clients, params object?[] args)
	{
		try
		{
			await clients.SendCoreAsync(method, args);
		}
		catch (Exception e)
		{
			logger.LogWarning(e, "Could not broadcast {Method}", method);
		}
	}
}
