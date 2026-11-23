using AnsibleUi.Abstractions.Interfaces;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AnsibleUi.Core.Services;

/// <summary>
///     Background loop that runs on a single API replica at a time: the holder of the
///     <paramref name="lockName" /> lease. The other replicas wait for it; when the leader stops, its
///     lease is released and another replica takes over, or after expiry if the leader died.
/// </summary>
public abstract class LeaderBackgroundService(IDistributedLock locks, string lockName, ILogger logger) : BackgroundService
{
	internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(5);

	/// <summary>Runs while this replica leads; <paramref name="ct" /> fires on shutdown or lost leadership.</summary>
	protected abstract Task RunAsLeaderAsync(CancellationToken ct);

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		while (!stoppingToken.IsCancellationRequested)
		{
			try
			{
				await LeadAsync(stoppingToken);
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				return;
			}
			catch (Exception e)
			{
				logger.LogError(e, "Leader election for {Lock} failed", lockName);
				try
				{
					await Task.Delay(RetryDelay, stoppingToken);
				}
				catch (OperationCanceledException)
				{
					return;
				}
			}
		}
	}

	private async Task LeadAsync(CancellationToken stoppingToken)
	{
		await using var lease = await locks.AcquireAsync(lockName, stoppingToken);
		using var leading = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lease.Lost);
		logger.LogInformation("This replica now leads {Lock}", lockName);
		try
		{
			await RunAsLeaderAsync(leading.Token);
		}
		catch (OperationCanceledException) when (lease.Lost.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
		{
			logger.LogWarning("Leadership of {Lock} lost", lockName);
		}
	}
}
