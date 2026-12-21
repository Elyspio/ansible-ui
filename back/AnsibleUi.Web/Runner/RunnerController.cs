using System.Security.Cryptography;
using System.Text;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using AnsibleUi.Core.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using MongoDB.Driver;

namespace AnsibleUi.Web.Runner;

[ApiController, Route("api/runner")]
public sealed class RunnerController(RunnerStore store, IConfiguration config, IRealtimeNotifier notifier) : Controller
{
	public override void OnActionExecuting(ActionExecutingContext context)
	{
		var expected = config["Runner:TokenSha256"];
		var token = Request.Headers["X-Runner-Token"].ToString();
		if (string.IsNullOrEmpty(expected) || token.Length < 32 ||
		    !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), SHA256.HashData(Encoding.UTF8.GetBytes(token))))
			context.Result = Unauthorized();
	}

	[HttpPost("publish")]
	public async Task<IActionResult> Publish(Publication publication, CancellationToken ct)
	{
		await store.PublishAsync(publication, ct);
		return Ok();
	}

	[HttpPost("acquire")]
	public async Task<IActionResult> Acquire(CancellationToken ct)
	{
		await store.EnsureIndexAsync(ct);
		for (int i = 0; i < 20; i++)
		{
			var run = await store.Runs.Find(r => r.Active).FirstOrDefaultAsync(ct);
			if (run is null)
			{
				if (await store.RefreshAsync(ct))
				{
					Response.Headers["X-Refresh"] = "true";
					return NoContent();
				}
				try
				{
					run = await store.Runs.FindOneAndUpdateAsync(r => r.Status == RunStatus.Queued && !r.Active && r.Authorization != null && r.Draft == null,
						Builders<Run>.Update.Set(r => r.Active, true).Set(r => r.Attempt, Guid.NewGuid())
							.Set(r => r.LastContact, DateTime.UtcNow),
						new FindOneAndUpdateOptions<Run> { Sort = Builders<Run>.Sort.Ascending(r => r.CreatedAt), ReturnDocument = ReturnDocument.After }, ct);
				}
				catch (MongoCommandException ex) when (ex.Code == 11000) { continue; }
			}
			if (run is not null) return Ok(new Assignment(run.Id, run.Attempt!.Value, run.Authorization!));
			await Task.Delay(1000, ct);
		}
		return NoContent();
	}

	[HttpPost("progress")]
	public async Task<ActionResult<Receipt>> Report(Progress progress, CancellationToken ct)
	{
		var run = await store.Runs.Find(r => r.Id == progress.Id && r.Attempt == progress.Attempt).FirstOrDefaultAsync(ct);
		if (run is null) return Conflict();
		// First contact commits the reservation. A concurrent cancellation wins or becomes a cancel request.
		if (run.Status == RunStatus.Queued && run.Active)
		{
			run = await store.Runs.FindOneAndUpdateAsync(r => r.Id == progress.Id && r.Attempt == progress.Attempt &&
				r.Active && r.Status == RunStatus.Queued,
				Builders<Run>.Update.Set(r => r.Status, RunStatus.Running).Set(r => r.StartedAt, DateTime.UtcNow),
				new FindOneAndUpdateOptions<Run> { ReturnDocument = ReturnDocument.After }, ct);
			if (run is null) return Conflict();
			await notifier.RunChangedAsync(run);
		}
		if (run.Status != RunStatus.Running || run.NextSequence != progress.Sequence)
			return new Receipt(run.CancelRequested, run.Status != RunStatus.Running, run.NextSequence);

		var update = Builders<Run>.Update.Set(r => r.LastContact, DateTime.UtcNow);
		if (progress.Output is { } chunk)
			update = update.Push(r => r.Output, chunk).Inc(r => r.NextSequence, 1);
		else if (progress.ExitCode is int exit)
		{
			var status = exit switch { -2 => RunStatus.Canceled, -3 => RunStatus.Interrupted, 0 => RunStatus.Succeeded, _ => RunStatus.Failed };
			update = update.Set(r => r.Active, false).Set(r => r.Status, status).Set(r => r.ExitCode, exit)
				.Set(r => r.Recap, RecapParser.Parse(string.Concat(run.Output)).ToList()).Set(r => r.FinishedAt, DateTime.UtcNow);
		}

		var saved = await store.Runs.FindOneAndUpdateAsync(r => r.Id == progress.Id && r.Attempt == progress.Attempt &&
			r.Status == RunStatus.Running && r.NextSequence == progress.Sequence, update,
			new FindOneAndUpdateOptions<Run> { ReturnDocument = ReturnDocument.After }, ct);
		if (saved is null) return Conflict();
		if (progress.Output is not null) await notifier.RunOutputAsync(saved.Id, progress.Output);
		if (saved.Status != RunStatus.Running) await notifier.RunChangedAsync(saved);
		return new Receipt(saved.CancelRequested, saved.Status != RunStatus.Running, saved.NextSequence);
	}
}
