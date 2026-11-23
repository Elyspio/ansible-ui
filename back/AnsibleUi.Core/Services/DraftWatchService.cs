using AnsibleUi.Abstractions.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AnsibleUi.Core.Services;

/// <summary>
///     Follows open Brouillons at the repository probe interval: reference-branch drift and pull request
///     outcome. One replica watches for all, so a Brouillon is fetched and archived once.
/// </summary>
public sealed class DraftWatchService(
	DraftService drafts,
	IRepositorySynchronizer synchronizer,
	IDistributedLock locks,
	IOptions<RepositorySynchronizationOptions> options,
	ILogger<DraftWatchService> logger) : LeaderBackgroundService(locks, LockNames.DraftWatch, logger)
{
	protected override async Task RunAsLeaderAsync(CancellationToken ct)
	{
		while (!ct.IsCancellationRequested)
		{
			try
			{
				var status = await synchronizer.GetStatusAsync(ct);
				await drafts.ReconcileAsync(status.RemoteRevision, ct);
			}
			catch (OperationCanceledException) when (ct.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception e)
			{
				logger.LogError(e, "Brouillon watch iteration failed");
			}
			await Task.Delay(options.Value.ProbeInterval, ct);
		}
	}
}
