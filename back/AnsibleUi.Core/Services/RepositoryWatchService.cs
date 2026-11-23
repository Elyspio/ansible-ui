using AnsibleUi.Abstractions.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AnsibleUi.Core.Services;

/// <summary>Probes the Révision distante; one replica probes for all since the published state is shared.</summary>
public sealed class RepositoryWatchService(
	IRepositorySynchronizer synchronizer,
	IDistributedLock locks,
	IOptions<RepositorySynchronizationOptions> options,
	ILogger<RepositoryWatchService> logger) : LeaderBackgroundService(locks, LockNames.RepositoryWatch, logger)
{
	protected override async Task RunAsLeaderAsync(CancellationToken ct)
	{
		while (!ct.IsCancellationRequested)
		{
			try
			{
				await synchronizer.SynchronizeAsync(ct);
				await Task.Delay(options.Value.ProbeInterval, ct);
			}
			catch (OperationCanceledException) when (ct.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception e)
			{
				logger.LogError(e, "Repository watch iteration failed");
			}
		}
	}
}
