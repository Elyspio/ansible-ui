using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using AnsibleUi.Sockets.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace AnsibleUi.Sockets;

/// <summary>
///     Best effort: REST stays the source of truth, so a failed broadcast (Redis backplane unreachable)
///     is logged and never fails nor delays the Run or the synchronization that triggered it.
/// </summary>
public sealed class RealtimeNotifier(IHubContext<RunHub> hub, ILogger<RealtimeNotifier> logger) : IRealtimeNotifier
{
	public Task RunOutputAsync(Guid runId, string chunk, int sequence = -1, int count = 1)
	{
		return Broadcast("runOutput", hub.Clients.Group(RunHub.GroupName(runId)), runId, chunk, sequence, count);
	}

	public Task RunChangedAsync(Run run)
	{
		return Broadcast("runChanged", hub.Clients.All, new
		{
			id = run.Id,
			playbook = run.Playbook,
			options = run.Options,
			draft = run.Draft,
			revision = run.Revision,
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
		return Broadcast("repositoryChanged", hub.Clients.All, status);
	}

	public Task RepositoryStatusChangedAsync(RepositoryStatus status)
	{
		return Broadcast("repositoryStatusChanged", hub.Clients.All, status);
	}

	/// <summary>Callers do not wait: an unreachable Redis holds each message for several seconds.</summary>
	private Task Broadcast(string method, IClientProxy clients, params object?[] args)
	{
		_ = SendAsync(method, clients, args);
		return Task.CompletedTask;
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
