using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using AnsibleUi.Adapters.MongoDB.Coordination;
using AnsibleUi.Adapters.MongoDB.Injections;
using AnsibleUi.Adapters.MongoDB.Mongo;
using AnsibleUi.Adapters.MongoDB.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Testcontainers.MongoDb;

namespace AnsibleUi.E2E;

/// <summary>Cross-replica coordination against a real MongoDB: each lock or store instance stands for one API replica.</summary>
public sealed class MongoCoordinationTests(MongoCoordinationTests.MongoFixture mongo) : IClassFixture<MongoCoordinationTests.MongoFixture>
{
	private readonly IMongoDatabase _database = mongo.Client.GetDatabase($"test-{Guid.NewGuid():N}");

	public sealed class MongoFixture : IAsyncLifetime
	{
		private readonly MongoDbContainer _container = new MongoDbBuilder("mongo:8.0").Build();
		public MongoClient Client { get; private set; } = null!;

		public async ValueTask InitializeAsync()
		{
			await _container.StartAsync();
			MongoMappings.Register();
			Client = new MongoClient(_container.GetConnectionString());
		}

		public async ValueTask DisposeAsync() => await _container.DisposeAsync();
	}

	[Fact]
	public async Task Lock_is_exclusive_across_replicas_until_released()
	{
		var ct = TestContext.Current.CancellationToken;
		var first = Locks();
		var second = Locks();

		var held = await first.TryAcquireAsync("repository", TimeSpan.Zero, ct);

		held.ShouldNotBeNull();
		(await second.TryAcquireAsync("repository", TimeSpan.FromMilliseconds(300), ct)).ShouldBeNull();
		(await second.TryAcquireAsync("drafts", TimeSpan.Zero, ct)).ShouldNotBeNull();
		await held.DisposeAsync();
		await using var next = await second.TryAcquireAsync("repository", TimeSpan.Zero, ct);
		next.ShouldNotBeNull();
	}

	[Fact]
	public async Task Waiting_replica_gets_the_lock_once_released()
	{
		var ct = TestContext.Current.CancellationToken;
		var first = Locks();
		var second = Locks();
		var held = await first.AcquireAsync("repository", ct);

		var waiting = second.AcquireAsync("repository", ct);
		await Task.Delay(200, ct);
		waiting.IsCompleted.ShouldBeFalse();
		await held.DisposeAsync();

		await using var acquired = await waiting.WaitAsync(TimeSpan.FromSeconds(5), ct);
	}

	[Fact]
	public async Task Renewed_lease_outlives_its_ttl()
	{
		var ct = TestContext.Current.CancellationToken;
		var holder = Locks(ttl: TimeSpan.FromSeconds(1), renew: TimeSpan.FromMilliseconds(200));
		await using var held = await holder.AcquireAsync("repository", ct);

		await Task.Delay(TimeSpan.FromSeconds(2), ct);

		(await Locks().TryAcquireAsync("repository", TimeSpan.Zero, ct)).ShouldBeNull();
		held.Lost.IsCancellationRequested.ShouldBeFalse();
	}

	[Fact]
	public async Task Lease_of_a_dead_replica_expires_and_is_taken_over()
	{
		var ct = TestContext.Current.CancellationToken;
		// Never renews in time: stands for a replica that died while holding the lock.
		var dead = Locks(ttl: TimeSpan.FromSeconds(1), renew: TimeSpan.FromMinutes(10));
		await dead.AcquireAsync("run-executor", ct);

		await using var takenOver = await Locks().TryAcquireAsync("run-executor", TimeSpan.FromSeconds(5), ct);

		takenOver.ShouldNotBeNull();
	}

	[Fact]
	public async Task Holder_learns_its_lease_was_lost()
	{
		var ct = TestContext.Current.CancellationToken;
		var holder = Locks(ttl: TimeSpan.FromSeconds(1), renew: TimeSpan.FromMilliseconds(100));
		await using var held = await holder.AcquireAsync("repository", ct);

		// Another owner took the document over, as after an expiry the holder missed.
		await _database.GetCollection<BsonDocument>("locks").UpdateOneAsync(
			new BsonDocument("_id", "repository"), new BsonDocument("$set", new BsonDocument("owner", "other")), cancellationToken: ct);

		await Task.Delay(TimeSpan.FromSeconds(3), held.Lost).ContinueWith(_ => { }, TaskScheduler.Default);
		held.Lost.IsCancellationRequested.ShouldBeTrue();
	}

	[Fact]
	public async Task Concurrent_status_updates_from_replicas_are_all_kept()
	{
		var ct = TestContext.Current.CancellationToken;
		var replicas = Enumerable.Range(0, 4).Select(_ => new RepositoryStateStore(_database)).ToList();

		await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
			replicas[i % replicas.Count].UpdateStatusAsync(status => status with { Error = status.Error + "x" }, ct)));

		(await replicas[0].GetStatusAsync(ct)).Error.ShouldBe(new string('x', 20));
	}

	[Fact]
	public async Task Snapshot_published_by_one_replica_is_read_by_another()
	{
		var ct = TestContext.Current.CancellationToken;
		var snapshot = new RepositorySnapshot(
			new string('a', 40),
			[new Playbook("playbooks/site.yml", "site", "base")],
			new Inventory(
				[new InventoryGroup("web", ["web-1"], [])],
				[new InventoryHost("web-1", "192.0.2.1", "Debian", "Debian", ["web"], "reachable", null, TimeSpan.FromHours(3), DateTimeOffset.UtcNow)]));

		await new RepositoryStateStore(_database).SaveSnapshotAsync(snapshot, ct);
		var reader = new RepositoryStateStore(_database);

		(await reader.GetSnapshotRevisionAsync(ct)).ShouldBe(snapshot.Revision);
		var read = (await reader.GetSnapshotAsync(ct)).ShouldNotBeNull();
		read.Playbooks.ShouldBe(snapshot.Playbooks);
		read.Inventory.Groups.Single().Hosts.ShouldBe(["web-1"]);
		read.Inventory.Hosts.Single().Uptime.ShouldBe(TimeSpan.FromHours(3));
	}

	[Theory]
	[InlineData("mongodb://db/app", 10, 10)]
	[InlineData("mongodb://db/app?retryWrites=true&socketTimeoutMS=3000", 3, 10)]
	[InlineData("mongodb://db/app?connectTimeoutMS=2000&sockettimeoutms=0", 0, 2)]
	public void Mongo_calls_are_bounded_unless_the_connection_string_decides(string connection, int socket, int connect)
	{
		var settings = DbModule.CreateSettings(connection);
		settings.SocketTimeout.ShouldBe(TimeSpan.FromSeconds(socket));
		settings.ConnectTimeout.ShouldBe(TimeSpan.FromSeconds(connect));
	}

	[Fact]
	public async Task Queued_run_is_claimed_by_a_single_replica()
	{
		var ct = TestContext.Current.CancellationToken;
		var runs = new RunRepository(_database);
		var queued = new Run { Playbook = "playbooks/site.yml", Options = new RunOptions(), RequestedBy = "user" };
		await runs.InsertAsync(queued, ct);

		var claims = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => new RunRepository(_database).ClaimNextQueuedAsync(DateTime.UtcNow, ct)));

		claims.Count(claim => claim is not null).ShouldBe(1);
		claims.Single(claim => claim is not null)!.Status.ShouldBe(RunStatus.Running);
		(await runs.CancelQueuedAsync(queued.Id, DateTime.UtcNow, ct)).ShouldBeFalse();
		(await runs.RequestCancelAsync(queued.Id, ct)).ShouldBeTrue();
		(await runs.IsCancelRequestedAsync(queued.Id, ct)).ShouldBeTrue();
		var interrupted = await runs.InterruptRunningAsync("[ansible-ui] Interrupted\n", DateTime.UtcNow, ct);
		interrupted.Single().Id.ShouldBe(queued.Id);
		var stored = (await runs.GetAsync(queued.Id, ct)).ShouldNotBeNull();
		stored.Status.ShouldBe(RunStatus.Interrupted);
		stored.Output.ShouldBe(["[ansible-ui] Interrupted\n"]);
		(await runs.HasPendingAsync(ct)).ShouldBeFalse();
	}

	private MongoDistributedLock Locks(TimeSpan? ttl = null, TimeSpan? renew = null) =>
		new(_database, NullLogger<MongoDistributedLock>.Instance)
		{
			Ttl = ttl ?? TimeSpan.FromSeconds(30),
			RenewInterval = renew ?? TimeSpan.FromSeconds(10),
			PollInterval = TimeSpan.FromMilliseconds(50)
		};
}
