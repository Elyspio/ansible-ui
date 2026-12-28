using AnsibleUi.Core.Services;
using Microsoft.Extensions.Options;
using System.Security.Claims;
using System.Security.Cryptography;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using AnsibleUi.Adapters.MongoDB.Repositories;
using AnsibleUi.Web.Runner;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;

namespace AnsibleUi.E2E;

public sealed class RunnerDeliveryTests(MongoCoordinationTests.MongoFixture mongo) : IClassFixture<MongoCoordinationTests.MongoFixture>
{
	[Fact]
	public async Task Replicas_recover_same_assignment_and_deduplicate_progress()
	{
		var ct = TestContext.Current.CancellationToken;
		var database = mongo.Client.GetDatabase($"runner-{Guid.NewGuid():N}");
		var repo = new RunRepository(database);
		var events = new Events();
		var store = new RunnerStore(database, events);
		using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
		var path = Path.GetTempFileName();
		try
		{
			await File.WriteAllTextAsync(path, key.ExportPkcs8PrivateKeyPem(), ct);
			await store.EnsureIndexAsync(ct);
			(await store.GetStatusAsync(ct)).LastHeartbeatAt.ShouldBeNull();
			await store.HeartbeatAsync(ct);
			(await new RunnerStore(database, events).GetStatusAsync(ct)).LastHeartbeatAt.ShouldNotBeNull();
			using var credentials = new RunnerCredentials(Options.Create(new RunnerOptions
			{
				Subject = "operator", Audience = "test", SigningKeyPath = path, TokenSha256 = new string('a', 64)
			}));
			var signer = new JobSigner(credentials, store, Options.Create(new Web.Auth.AuthOptions { Authority = "issuer" }));
			var run = new Run { Playbook = "playbooks/ping.yml", RequestedBy = "user", Options = new() };
			await store.PublishAsync(new(new("revision", [Playbook.FromPath(run.Playbook)], new([], [])), []), ct);
			var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "operator")], "test"));
			var forbidden = await Should.ThrowAsync<AnsibleUi.Abstractions.Exceptions.HttpException>(() => signer.AuthorizeAsync(run, new ClaimsPrincipal(), ct));
			forbidden.StatusCode.ShouldBe(403);
			await signer.AuthorizeAsync(run, user, ct);
			await repo.InsertAsync(run, ct);
			var lifetime = new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance);
			RunnerController Replica() => new(new RunnerStore(database, events), new RunnerDelivery(store, events), credentials,
				new ScheduleStore(database, store, events), lifetime)
			{
				ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
			};
			await store.SynchronizeAsync(ct);
			(await store.RefreshAsync(ct)).ShouldBeTrue();
			var first = (await Replica().Acquire(ct)).ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<Assignment>();
			var retry = (await Replica().Acquire(ct)).ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<Assignment>();
			retry.Attempt.ShouldBe(first.Attempt);
			(await repo.GetAsync(run.Id, ct))!.Status.ShouldBe(RunStatus.Queued);
			retry.Job.Verify(key, run.Id, "test", "issuer", "operator", DateTimeOffset.UtcNow).Playbook.ShouldBe(run.Playbook);
			var start = new Progress(run.Id, first.Attempt, 0, Start: true);
			(await Replica().Report(start, ct)).Started.ShouldBeTrue();
			(await Replica().Report(start, ct)).Started.ShouldBeFalse();
			var chunk = new Progress(run.Id, first.Attempt, 0, "out", Rest: ["put"]);
			(await Replica().Report(chunk, ct)).Next.ShouldBe(2);
			(await Replica().Report(chunk, ct)).Next.ShouldBe(2);
			(await repo.GetAsync(run.Id, ct))!.Status.ShouldBe(RunStatus.Running);
			var line = new string('x', 1024);
			for (int offset = 0; offset < 2000; offset += 64)
			{
				int count = Math.Min(64, 2000 - offset);
				var batch = new Progress(run.Id, first.Attempt, offset + 2, line, Rest: Enumerable.Repeat(line, count - 1).ToList());
				(await Replica().Report(batch, ct)).Next.ShouldBe(offset + 2 + count);
				(await Replica().Report(batch, ct)).Next.ShouldBe(offset + 2 + count);
			}
			var final = new Progress(run.Id, first.Attempt, 2002, ExitCode: 0);
			(await Replica().Report(final, ct)).Finished.ShouldBeTrue();
			(await Replica().Report(final, ct)).Finished.ShouldBeTrue();
			string.Concat((await repo.GetAsync(run.Id, ct))!.Output).ShouldBe("output" + new string('x', 2000 * 1024));
			(await repo.ListAsync(0, 10, ct)).Single().Status.ShouldBe(RunStatus.Succeeded);

			var restored = new Run { Playbook = run.Playbook, RequestedBy = "user", Options = new() };
			await signer.AuthorizeAsync(restored, user, ct);
			await repo.InsertAsync(restored, ct);
			var resumed = (await store.AcquireAsync(ct)).Item1!;
			(await Replica().Report(start with { Id = restored.Id, Attempt = resumed.Attempt }, ct)).Started.ShouldBeTrue();
			await Replica().Report(chunk with { Id = restored.Id, Attempt = resumed.Attempt }, ct);
			(await Replica().Report(start with { Id = restored.Id, Attempt = resumed.Attempt }, ct)).Started.ShouldBeFalse();
			(await store.IsStaleAsync(DateTime.UtcNow.AddMinutes(-10), ct)).ShouldBeFalse();
			await store.Runs.UpdateOneAsync(r => r.Id == restored.Id, Builders<Run>.Update.Set(r => r.LastContact, DateTime.UtcNow.AddMinutes(-1)), cancellationToken: ct);
			(await store.IsStaleAsync(DateTime.UtcNow.AddMinutes(-10), ct)).ShouldBeTrue();
			(await Replica().Report(new(restored.Id, resumed.Attempt, 0, Abort: true), ct)).Finished.ShouldBeTrue();
			var interrupted = (await repo.GetAsync(restored.Id, ct))!;
			interrupted.Status.ShouldBe(RunStatus.Interrupted);
			interrupted.Output.ShouldBe(["output"]);
			interrupted.Active.ShouldBeFalse();

			var canceled = new Run { Playbook = run.Playbook, RequestedBy = "user", Options = new() };
			await signer.AuthorizeAsync(canceled, user, ct);
			await repo.InsertAsync(canceled, ct);
			var reserved = (await Replica().Acquire(ct)).ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<Assignment>();
			(await repo.CancelQueuedAsync(canceled.Id, DateTime.UtcNow, ct)).ShouldBeTrue();
			(await Replica().Report(new Progress(canceled.Id, reserved.Attempt, 0), ct)).Finished.ShouldBeTrue();
			(await repo.GetAsync(canceled.Id, ct))!.Status.ShouldBe(RunStatus.Canceled);
			var old = new Run { Playbook = run.Playbook, RequestedBy = "old", Options = new(), CreatedAt = DateTime.UtcNow.AddDays(-1) };
			await database.GetCollection<Run>("runs").InsertOneAsync(old, cancellationToken: ct);
			(await repo.ListAsync(3, 1, ct)).Single().Id.ShouldBe(old.Id);
			await store.RejectRevisionAsync(null, ct);
			(await store.GetStatusAsync(ct)).IsDegraded.ShouldBeTrue();
			var denied = await Should.ThrowAsync<AnsibleUi.Abstractions.Exceptions.HttpException>(() => signer.AuthorizeAsync(run, user, ct));
			denied.StatusCode.ShouldBe(409);

			// The worker polls without pause: a stopping replica must not wait for the end of the long poll.
			var polling = Replica().Acquire(ct);
			lifetime.StopApplication();
			(await polling.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeOfType<NoContentResult>();
		}
		finally { File.Delete(path); }
	}

	[Fact]
	public async Task Concurrent_replicas_reserve_a_single_run()
	{
		var ct = TestContext.Current.CancellationToken;
		var database = mongo.Client.GetDatabase($"reserve-{Guid.NewGuid():N}");
		var replicas = Enumerable.Range(0, 8).Select(_ => new RunnerStore(database, new Events())).ToList();
		await Task.WhenAll(replicas.Select(r => r.EnsureIndexAsync(ct)));
		await replicas[0].Runs.InsertManyAsync(Enumerable.Range(0, 8).Select(_ => new Run
		{
			Playbook = "playbooks/ping.yml", RequestedBy = "user", Options = new(), Authorization = new([1], [2])
		}), cancellationToken: ct);

		var results = await Task.WhenAll(replicas.Select(r => r.AcquireAsync(ct)));

		results.Where(r => r.Item1 is not null).Select(r => r.Item1!.Attempt).Distinct().Count().ShouldBe(1);
		(await replicas[0].Runs.CountDocumentsAsync(r => r.Active, cancellationToken: ct)).ShouldBe(1);
	}

	[Fact]
	public async Task Pending_revision_keeps_the_publication_and_relays_one_proof()
	{
		var ct = TestContext.Current.CancellationToken;
		var store = new RunnerStore(mongo.Client.GetDatabase($"approval-{Guid.NewGuid():N}"), new Events());
		var pending = new PendingRevision("new", "content", "challenge", DateTime.UtcNow.AddMinutes(10), "ansible.example.org", ["credential"]);
		var proof = new RevisionProof("challenge", "credential", "client", "authenticator", "signature");

		await store.RejectRevisionAsync(pending, ct);
		(await Should.ThrowAsync<AnsibleUi.Abstractions.Exceptions.HttpException>(() => store.GetSnapshotAsync(ct))).StatusCode.ShouldBe(503);

		await store.PublishAsync(new(new("old", [], new([], [])), []), ct);
		(await store.GetPendingRevisionAsync(ct)).ShouldBeNull();
		await store.SynchronizeAsync(ct);
		await store.RejectRevisionAsync(pending, ct);
		(await store.RefreshAsync(ct)).ShouldBeFalse();
		(await store.GetSnapshotAsync(ct)).Revision.ShouldBe("old");
		var read = (await store.GetPendingRevisionAsync(ct))!;
		read.Content.ShouldBe("content");
		read.CredentialIds.ShouldBe(["credential"]);
		var status = await store.GetStatusAsync(ct);
		(status.Revision, status.PendingRevision, status.IsApproving).ShouldBe(("old", "new", false));

		(await Should.ThrowAsync<AnsibleUi.Abstractions.Exceptions.HttpException>(
			() => store.SubmitProofAsync(proof with { Challenge = "other" }, ct))).StatusCode.ShouldBe(409);
		(await store.HasProofAsync(ct)).ShouldBeFalse();
		(await store.SubmitProofAsync(proof, ct)).IsApproving.ShouldBeTrue();
		// The worker repeating or renewing its request must not lose the proof.
		await store.RejectRevisionAsync(pending with { Challenge = "renewed" }, ct);
		(await store.HasProofAsync(ct)).ShouldBeTrue();
		(await store.TakeProofAsync(ct)).ShouldBe(proof);
		(await store.TakeProofAsync(ct)).ShouldBeNull();
		// The worker never received it: the operator must be able to sign again.
		await store.RejectRevisionAsync(pending, ct);
		(await store.GetStatusAsync(ct)).IsApproving.ShouldBeFalse();

		await store.RejectRevisionAsync(pending with { Challenge = "next", Error = "refused" }, ct);
		(await store.GetStatusAsync(ct)).IsApproving.ShouldBeFalse();
		(await store.GetPendingRevisionAsync(ct))!.Error.ShouldBe("refused");
		await store.RejectRevisionAsync(pending with { Challenge = "expired", Expires = DateTime.UtcNow.AddSeconds(-1) }, ct);
		await Should.ThrowAsync<AnsibleUi.Abstractions.Exceptions.HttpException>(() => store.SubmitProofAsync(proof with { Challenge = "expired" }, ct));
	}

	[Fact]
	public async Task Scheduled_runs_are_idempotent_and_pause_survives_publication()
	{
		var ct = TestContext.Current.CancellationToken;
		var database = mongo.Client.GetDatabase($"schedule-{Guid.NewGuid():N}");
		var events = new Events();
		var store = new RunnerStore(database, events);
		await store.EnsureIndexAsync(ct);
		var controls = new ScheduleStore(database, store, events);
		var launcher = new RunLauncher(new RunRepository(database), events);
		using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
		var path = Path.GetTempFileName();
		try
		{
			await File.WriteAllTextAsync(path, key.ExportPkcs8PrivateKeyPem(), ct);
			using var credentials = new RunnerCredentials(Options.Create(new RunnerOptions
			{
				Subject = "operator", Audience = "test", SigningKeyPath = path, TokenSha256 = new string('a', 64)
			}));
			var signer = new JobSigner(credentials, store, Options.Create(new Web.Auth.AuthOptions { Authority = "issuer" }));
			var now = DateTimeOffset.UtcNow;
			var p = new ScheduleProfile { Id = "audit", Playbook = "playbooks/ping.yml",
				OffsetMinutes = now.Minute };
			var paused = p with { Id = "paused" };
			var publication = new Publication(new(new string('a', 40), [Playbook.FromPath(p.Playbook)], new([], [])), []);
			await controls.PauseAsync(paused.Id, true, ct);
			await controls.ReportAsync(new(1, [p, paused]), ct);
			await store.PublishAsync(publication, ct);
			Task Submit(ScheduleProfile profile) => signer.SubmitScheduledAsync(
				new(profile, profile.RunId("test", profile.Slot(now))), controls, launcher, ct);
			await Submit(paused);
			await store.RejectRevisionAsync(null, ct);
			var refused = await Should.ThrowAsync<AnsibleUi.Abstractions.Exceptions.HttpException>(() => Submit(p));
			refused.StatusCode.ShouldBe(409);
			// A schedule follows the approved revision, without a new signature.
			var approved = new string('b', 40);
			await store.PublishAsync(publication with { Snapshot = publication.Snapshot with { Revision = approved } }, ct);
			(await controls.ListAsync(ct)).Schedules[0].Blocked.ShouldBeNull();
			await Task.WhenAll(Submit(p), Submit(p));
			var views = (await controls.ListAsync(ct)).Schedules;
			views[1].Paused.ShouldBeTrue();
			views[1].History.ShouldBeEmpty();
			views[0].History.Count.ShouldBe(1);
			views[0].Overdue.ShouldBeFalse();
			(await controls.ReadAsync(p.Id, ct))!.Reason.ShouldBeNull();
			await database.GetCollection<ScheduleStore.Control>("schedule_controls").UpdateOneAsync(c => c.Id == p.Id,
				Builders<ScheduleStore.Control>.Update.Set(c => c.ActivatedAt, now.AddHours(-3).UtcDateTime), cancellationToken: ct);
			var overdue = (await controls.ListAsync(ct)).Schedules[0];
			overdue.Overdue.ShouldBeTrue();
			overdue.SkippedAt.ShouldBe(p.Slot(now).AddHours(-1).UtcDateTime);
			await controls.PauseAsync(p.Id, true, ct);
			await Submit(p);
			(await controls.ReadAsync(p.Id, ct))!.SkippedAt.ShouldBeNull();
			await controls.PauseAsync(p.Id, false, ct);
			(await controls.ListAsync(ct)).Schedules[0].Overdue.ShouldBeFalse();
			var assignment = (await store.AcquireAsync(ct)).Item1!;
			var job = assignment.Job.Verify(key, assignment.Id, "test", "issuer", "operator", DateTimeOffset.UtcNow, true);
			p.Check(job, now);
			job.Revision.ShouldBe(approved);
			Should.Throw<InvalidDataException>(() => assignment.Job.Verify(key, assignment.Id, "test", "issuer", "operator", now));
		}
		finally { File.Delete(path); }
	}

	[Fact]
	public async Task Schedule_change_is_relayed_once_and_its_answer_is_displayed()
	{
		var ct = TestContext.Current.CancellationToken;
		var database = mongo.Client.GetDatabase($"change-{Guid.NewGuid():N}");
		var events = new Events();
		var store = new RunnerStore(database, events);
		var schedules = new ScheduleStore(database, store, events);
		var change = new SignedScheduleChange("content", new("challenge", "credential", "client", "authenticator", "signature"));
		var p = new ScheduleProfile { Id = "audit", Playbook = "playbooks/ping.yml" };
		await store.PublishAsync(new(new(new string('a', 40), [], new([], [])), []), ct);
		async Task RefusedAsync() => (await Should.ThrowAsync<AnsibleUi.Abstractions.Exceptions.HttpException>(
			() => schedules.SubmitChangeAsync(change, ct))).StatusCode.ShouldBe(409);

		await RefusedAsync();
		await schedules.ReportAsync(new(1, [p]), ct);
		await RefusedAsync();
		var editing = new ScheduleEditing("test", [p.Playbook], [""], "ansible.example.org", ["credential"]);
		await schedules.ReportAsync(new(1, [p], editing), ct);
		await schedules.PauseAsync(p.Id, true, ct);
		await schedules.SubmitChangeAsync(change, ct);
		await RefusedAsync();
		// The regular report of the worker must not lose the change.
		await schedules.ReportAsync(new(1, [p], editing), ct);
		(await schedules.HasChangeAsync(ct)).ShouldBeTrue();
		(await schedules.ListAsync(ct)).Changing.ShouldBeTrue();
		(await schedules.TakeChangeAsync(ct)).ShouldBe(change);
		(await schedules.TakeChangeAsync(ct)).ShouldBeNull();

		await schedules.ReportAsync(new(2, [], editing, new("challenge", null)), ct);
		var list = await schedules.ListAsync(ct);
		(list.Schedules.Count, list.Version, list.Changing, list.Outcome).ShouldBe((0, 2, false, new("challenge", null)));
		list.Editing!.Limits.ShouldBe([""]);
		await schedules.ReportAsync(new(3, [p], editing), ct);
		(await schedules.ListAsync(ct)).Schedules.Single().Paused.ShouldBeFalse();

		// A change the worker never took must not block the next one, nor reach a later worker.
		await schedules.SubmitChangeAsync(change, ct);
		await database.GetCollection<MongoDB.Bson.BsonDocument>("schedule_state").UpdateOneAsync(
			Builders<MongoDB.Bson.BsonDocument>.Filter.Empty,
			Builders<MongoDB.Bson.BsonDocument>.Update.Set("submittedAt", DateTime.UtcNow.AddMinutes(-11)), cancellationToken: ct);
		(await schedules.HasChangeAsync(ct)).ShouldBeFalse();
		await schedules.SubmitChangeAsync(change, ct);
		(await schedules.HasChangeAsync(ct)).ShouldBeTrue();
	}

	private sealed class Events : IRealtimeNotifier
	{
		public Task RunOutputAsync(Guid id, string chunk, int sequence = -1, int count = 1) => Task.CompletedTask;
		public Task RunChangedAsync(Run run) => Task.CompletedTask;
		public Task RepositoryChangedAsync(RepositoryStatus status) => Task.CompletedTask;
		public Task RepositoryStatusChangedAsync(RepositoryStatus status) => Task.CompletedTask;
	}
}
