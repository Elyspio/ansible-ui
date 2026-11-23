using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using AnsibleUi.Core.Services;
using AnsibleUi.Core.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace AnsibleUi.Core.Tests;

public sealed class LeaderBackgroundServiceTests
{
	[Fact]
	public async Task Only_the_leader_replica_probes_and_another_takes_over_when_it_stops()
	{
		var ct = TestContext.Current.CancellationToken;
		var locks = new InMemoryDistributedLock();
		var firstProbes = new CountingSynchronizer();
		var secondProbes = new CountingSynchronizer();
		using var first = Watch(firstProbes, locks);
		using var second = Watch(secondProbes, locks);

		await first.StartAsync(ct);
		await EventuallyAsync(() => firstProbes.Count > 0);
		await second.StartAsync(ct);
		await Task.Delay(50, ct);

		secondProbes.Count.ShouldBe(0);
		await first.StopAsync(ct);
		await EventuallyAsync(() => secondProbes.Count > 0);
		await second.StopAsync(ct);
	}

	[Fact]
	public async Task Leader_stops_probing_when_its_lease_is_lost_and_competes_again()
	{
		var ct = TestContext.Current.CancellationToken;
		var locks = new InMemoryDistributedLock();
		var probes = new CountingSynchronizer();
		using var watch = Watch(probes, locks);
		await watch.StartAsync(ct);
		await EventuallyAsync(() => probes.Count > 0);
		var acquisitions = locks.Acquisitions;

		locks.Expire(LockNames.RepositoryWatch);

		await EventuallyAsync(() => locks.Acquisitions > acquisitions);
		await watch.StopAsync(ct);
	}

	private static RepositoryWatchService Watch(IRepositorySynchronizer synchronizer, IDistributedLock locks) => new(
		synchronizer,
		locks,
		Options.Create(new RepositorySynchronizationOptions { ProbeInterval = TimeSpan.FromMilliseconds(5) }),
		NullLogger<RepositoryWatchService>.Instance);

	private static async Task EventuallyAsync(Func<bool> condition)
	{
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		while (!condition())
			await Task.Delay(5, timeout.Token);
	}

	private sealed class CountingSynchronizer : IRepositorySynchronizer
	{
		private int _count;
		public int Count => Volatile.Read(ref _count);

		public Task<RepositoryStatus> SynchronizeAsync(CancellationToken ct = default)
		{
			Interlocked.Increment(ref _count);
			return Task.FromResult(RepositoryStatus.Initial);
		}

		public Task<RepositoryStatus> GetStatusAsync(CancellationToken ct = default) => Task.FromResult(RepositoryStatus.Initial);
		public Task<RepositorySnapshot> GetSnapshotAsync(CancellationToken ct = default) => throw new NotSupportedException();
		public Task<Inventory> GetInventoryAsync(CancellationToken ct = default) => throw new NotSupportedException();
		public Task<string?> GetHostVarsAsync(string host, CancellationToken ct = default) => throw new NotSupportedException();
		public Task ClearStaleRunActivityAsync(CancellationToken ct = default) => Task.CompletedTask;
		public Task<int> ExecutePlaybookAsync(string playbook, RunOptions options, string? workingDirectory, Func<string, Task> onOutput, CancellationToken ct) =>
			throw new NotSupportedException();
	}
}
