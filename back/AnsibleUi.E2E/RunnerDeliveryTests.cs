using System.Security.Claims;
using System.Security.Cryptography;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using AnsibleUi.Adapters.MongoDB.Repositories;
using AnsibleUi.Web.Runner;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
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
			var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
			{
				["Runner:Subject"] = "operator", ["Runner:Audience"] = "test",
				["Runner:SigningKeyPath"] = path, ["Auth:Authority"] = "issuer"
			}).Build();
			var run = new Run { Playbook = "playbooks/ping.yml", RequestedBy = "user", Options = new() };
			await store.PublishAsync(new(new("revision", [Playbook.FromPath(run.Playbook)], new([], [])), []), ct);
			var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "operator")], "test"));
			await new JobSigner(config, store).AuthorizeAsync(run, user, ct);
			await repo.InsertAsync(run, ct);
			RunnerController Replica() => new(new RunnerStore(database, events), config, events)
			{
				ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
			};
			var first = (await Replica().Acquire(ct)).ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<Assignment>();
			var retry = (await Replica().Acquire(ct)).ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<Assignment>();
			retry.Attempt.ShouldBe(first.Attempt);
			(await repo.GetAsync(run.Id, ct))!.Status.ShouldBe(RunStatus.Queued);
			retry.Job.Verify(key, run.Id, "test", "issuer", "operator", DateTimeOffset.UtcNow).Playbook.ShouldBe(run.Playbook);
			var chunk = new Progress(run.Id, first.Attempt, 0, "output");
			(await Replica().Report(chunk, ct)).Value!.Next.ShouldBe(1);
			(await Replica().Report(chunk, ct)).Value!.Next.ShouldBe(1);
			(await repo.GetAsync(run.Id, ct))!.Status.ShouldBe(RunStatus.Running);
			var final = new Progress(run.Id, first.Attempt, 1, ExitCode: 0);
			(await Replica().Report(final, ct)).Value!.Finished.ShouldBeTrue();
			(await Replica().Report(final, ct)).Value!.Finished.ShouldBeTrue();
			(await repo.GetAsync(run.Id, ct))!.Output.ShouldBe(["output"]);
			(await repo.ListAsync(0, 10, ct)).Single().Status.ShouldBe(RunStatus.Succeeded);

			var canceled = new Run { Playbook = run.Playbook, RequestedBy = "user", Options = new() };
			await new JobSigner(config, store).AuthorizeAsync(canceled, user, ct);
			await repo.InsertAsync(canceled, ct);
			var reserved = (await Replica().Acquire(ct)).ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<Assignment>();
			(await repo.CancelQueuedAsync(canceled.Id, DateTime.UtcNow, ct)).ShouldBeTrue();
			(await Replica().Report(new Progress(canceled.Id, reserved.Attempt, 0), ct)).Value!.Finished.ShouldBeTrue();
			(await repo.GetAsync(canceled.Id, ct))!.Status.ShouldBe(RunStatus.Canceled);
		}
		finally { File.Delete(path); }
	}

	private sealed class Events : IRealtimeNotifier
	{
		public Task RunOutputAsync(Guid id, string chunk) => Task.CompletedTask;
		public Task RunChangedAsync(Run run) => Task.CompletedTask;
		public Task RepositoryChangedAsync(RepositoryStatus status) => Task.CompletedTask;
		public Task RepositoryStatusChangedAsync(RepositoryStatus status) => Task.CompletedTask;
	}
}
