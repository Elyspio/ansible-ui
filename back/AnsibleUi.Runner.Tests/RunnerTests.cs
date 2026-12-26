using Microsoft.Extensions.Configuration;
using System.Security.Cryptography;
using AnsibleUi.Abstractions.Models;
using AnsibleUi.Runner;
using Shouldly;
using Xunit;

namespace AnsibleUi.Runner.Tests;

public sealed class RunnerTests
{
	[Fact]
	public void Rejects_tampering_other_subjects_and_expired_orders()
	{
		using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
		var now = DateTimeOffset.UtcNow;
		var id = Guid.NewGuid();
		var order = new Manifest(id, "lab", "issuer", "operator", "revision", "playbooks/test.yml", new(), now.AddMinutes(2));
		var signed = SignedJob.Sign(order, key);
		signed.Verify(key, id, "lab", "issuer", "operator", now).ShouldBe(order);
		Should.Throw<InvalidDataException>(() => signed.Verify(key, id, "lab", "issuer", "someone", now));
		Should.Throw<InvalidDataException>(() => signed.Verify(key, id, "lab", "issuer", "operator", now.AddMinutes(3)));
		Should.Throw<InvalidDataException>(() => signed.Verify(key, Guid.NewGuid(), "lab", "issuer", "operator", now));
		signed.Payload[10] ^= 1;
		Should.Throw<InvalidDataException>(() => signed.Verify(key, id, "lab", "issuer", "operator", now));
	}

	[Fact]
	public void Crash_recovers_output_without_replaying_work()
	{
		var folder = Directory.CreateTempSubdirectory();
		try
		{
			var path = Path.Combine(folder.FullName, "runs.db");
			var id = Guid.NewGuid();
			var attempt = Guid.NewGuid();
			using (var journal = new Journal(path))
			{
				journal.Begin(id, attempt).ShouldBeTrue();
				journal.Append(id, 0, "started");
			}
			using var recovered = new Journal(path);
			recovered.Next(0).ShouldBe(new Progress(id, attempt, 0, "started"));
			recovered.Next(1)!.ExitCode.ShouldBe(-3);
			recovered.Acknowledge(id);
			recovered.Next(0).ShouldBeNull();
			recovered.Begin(id, Guid.NewGuid()).ShouldBeFalse();
		}
		finally { folder.Delete(true); }
	}

	[Fact]
	public void Pending_output_is_batched_and_an_orphan_finishes_without_a_restart()
	{
		using var journal = new Journal(":memory:");
		var id = Guid.NewGuid();
		journal.Begin(id, Guid.NewGuid()).ShouldBeTrue();
		for (var i = 0; i < 128; i++) journal.Append(id, i, new string('x', 1024));
		journal.InterruptOrphans();
		journal.Next(0)!.Rest!.Count.ShouldBe(63);
		journal.Next(64)!.Rest!.Count.ShouldBe(63);
		journal.Next(128)!.ExitCode.ShouldBe(-3);
	}

	[Fact]
	public void Local_policy_rejects_traversal_missing_limits_and_diff()
	{
		var folder = Directory.CreateTempSubdirectory();
		try
		{
			folder.CreateSubdirectory("playbooks");
			const string path = "playbooks/test.yml";
			File.WriteAllText(Path.Combine(folder.FullName, path), "");
			var config = new ConfigurationManager { ["AllowedPlaybooks:0"] = path };
			var job = new Manifest(Guid.NewGuid(), "lab", "issuer", "operator", "revision", path, new(), DateTimeOffset.UtcNow.AddMinutes(2));
			Should.Throw<InvalidDataException>(() => Execution.Prepare(job, config, folder.FullName));
			config["AllowedLimits:0"] = "";
			Execution.Prepare(job, config, folder.FullName).ArgumentList.Single().ShouldBe(path);
			Should.Throw<InvalidDataException>(() => Execution.Prepare(job with { Options = new() { Diff = true } }, config, folder.FullName));
			config["AllowedPlaybooks:1"] = "playbooks/../test.yml";
			Should.Throw<InvalidDataException>(() => Execution.Prepare(job with { Playbook = "playbooks/../test.yml" }, config, folder.FullName));
		}
		finally { folder.Delete(true); }
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task Terminal_receipt_stops_execution_without_discarding_late_output(bool cancel)
	{
		using var journal = new Journal(":memory:");
		using var job = new CancellationTokenSource();
		var id = Guid.NewGuid();
		journal.Begin(id, Guid.NewGuid()).ShouldBeTrue();
		var delivery = new ProgressDelivery(journal, _ => Task.FromResult(new Receipt(cancel, true, 0)), TimeProvider.System);
		await delivery.FlushAsync(job, TestContext.Current.CancellationToken);
		job.IsCancellationRequested.ShouldBeTrue();
		journal.Append(id, 0, "last line");
		journal.Next(0)!.Output.ShouldBe("last line");
		journal.Finish(id, -2);
		await delivery.FlushAsync(null, TestContext.Current.CancellationToken);
		journal.Next(0).ShouldBeNull();
		journal.Begin(id, Guid.NewGuid()).ShouldBeFalse();
	}

	[Fact]
	public async Task Start_is_repeated_when_an_api_replica_dies_but_not_after_a_refusal_or_expiry()
	{
		var ct = TestContext.Current.CancellationToken;
		using var journal = new Journal(":memory:");
		var answers = new Queue<Func<Receipt>>([
			() => throw new HttpRequestException("Connection refused"),
			() => throw new HttpRequestException("Bad gateway", null, System.Net.HttpStatusCode.BadGateway),
			() => new Receipt(false, false, 0, Started: true),
			() => throw new HttpRequestException("Unauthorized", null, System.Net.HttpStatusCode.Unauthorized),
			() => throw new HttpRequestException("Connection refused")
		]);
		var delivery = new ProgressDelivery(journal, item =>
		{
			item.Start.ShouldBeTrue();
			return Task.FromResult(answers.Dequeue()());
		}, TimeProvider.System);
		var validations = 0;
		Task<Receipt> StartAsync(int minutes) => delivery.StartAsync(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(minutes), () =>
		{
			validations++;
			return Task.CompletedTask;
		}, ct);

		(await StartAsync(1)).Started.ShouldBeTrue();
		answers.Count.ShouldBe(2);
		validations.ShouldBe(2);
		await Should.ThrowAsync<HttpRequestException>(() => StartAsync(1));
		await Should.ThrowAsync<HttpRequestException>(() => StartAsync(-1));
		answers.ShouldBeEmpty();
	}

	[Fact]
	public async Task Start_is_not_repeated_when_upstream_moved_during_the_outage()
	{
		var ct = TestContext.Current.CancellationToken;
		using var journal = new Journal(":memory:");
		var requests = 0;
		var delivery = new ProgressDelivery(journal, _ =>
		{
			requests++;
			throw new HttpRequestException("Connection refused");
		}, TimeProvider.System);

		await Should.ThrowAsync<InvalidDataException>(() => delivery.StartAsync(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(1),
			() => throw new InvalidDataException("Stale revision or approval"), ct));

		requests.ShouldBe(1);
	}

	private sealed class Clock : TimeProvider
	{
		public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
		public override DateTimeOffset GetUtcNow() => Now;
	}

	[Fact]
	public async Task Failed_publication_backs_off_even_on_refresh_and_reuses_facts()
	{
		var clock = new Clock();
		var schedule = new PublicationSchedule(clock);
		var collections = 0;
		var posts = 0;
		var revision = "a";
		Task Tick() => schedule.TryPublishAsync(() => Task.FromResult(revision), sha =>
		{
			collections++;
			return Task.FromResult(new Publication(new(sha, [], new([], [])), []));
		}, _ => ++posts <= 2 ? Task.FromException(new HttpRequestException()) : Task.CompletedTask,
			TestContext.Current.CancellationToken);

		await Tick();
		schedule.RequestRefresh().ShouldBeFalse();
		clock.Now = clock.Now.AddSeconds(29);
		await Tick();
		posts.ShouldBe(1);
		clock.Now = clock.Now.AddSeconds(1);
		await Tick();
		clock.Now = clock.Now.AddSeconds(59);
		await Tick();
		posts.ShouldBe(2);
		clock.Now = clock.Now.AddSeconds(1);
		await Tick();
		clock.Now = clock.Now.AddMinutes(2);
		await Tick();
		posts.ShouldBe(4);
		collections.ShouldBe(1);
		clock.Now = clock.Now.AddMinutes(20);
		await Tick();
		collections.ShouldBe(2);
		revision = "b";
		clock.Now = clock.Now.AddMinutes(2);
		await Tick();
		collections.ShouldBe(3);
		schedule.RequestRefresh().ShouldBeTrue();
		await Tick();
		collections.ShouldBe(4);
	}
}
