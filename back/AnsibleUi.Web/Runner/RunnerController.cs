using System.Security.Cryptography;
using System.Text;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using AnsibleUi.Core.Services;
using AnsibleUi.Adapters.MongoDB.Repositories;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace AnsibleUi.Web.Runner;

[ApiController, Route("api/runner")]
public sealed class RunnerController(IRunnerQueue store, RunnerDelivery delivery, RunnerCredentials credentials,
	ScheduleStore schedules, IHostApplicationLifetime lifetime) : Controller
{
	public override void OnActionExecuting(ActionExecutingContext context)
	{
		var expected = credentials.Hash;
		var token = Request.Headers["X-Runner-Token"].ToString();
		if (token.Length < 32 ||
		    !CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(Encoding.UTF8.GetBytes(token))))
			context.Result = Unauthorized();
	}

	[HttpPost("unapproved")]
	public Task Unapproved(CancellationToken ct) => store.RejectRevisionAsync(null, ct);

	[HttpPost("pending")]
	public Task Pending(PendingRevision pending, CancellationToken ct) => store.RejectRevisionAsync(pending, ct);

	[HttpPost("proof")]
	public async Task<IActionResult> Proof(CancellationToken ct) =>
		await store.TakeProofAsync(ct) is { } proof ? Ok(proof) : NoContent();

	[HttpPost("heartbeat")]
	public Task Heartbeat(CancellationToken ct) => store.HeartbeatAsync(ct);

	[HttpPost("publish")]
	public async Task<IActionResult> Publish(Publication publication, CancellationToken ct)
	{
		await store.PublishAsync(publication, ct);
		return Ok();
	}

	[HttpPost("scheduled")]
	public Task Scheduled(ScheduleRequest request, [FromServices] JobSigner signer, [FromServices] RunLauncher launcher, CancellationToken ct) =>
		signer.SubmitScheduledAsync(request, schedules, launcher, ct);

	[HttpPost("schedules")]
	public Task Schedules(ScheduleState state, CancellationToken ct) => schedules.ReportAsync(state, ct);

	[HttpPost("schedule-change")]
	public async Task<IActionResult> ScheduleChange(CancellationToken ct) =>
		await schedules.TakeChangeAsync(ct) is { } change ? Ok(change) : NoContent();

	[HttpPost("acquire")]
	public async Task<IActionResult> Acquire(CancellationToken ct)
	{
		// A stopping instance hands the worker over to another one instead of holding its shutdown.
		for (int i = 0; i < 20 && !lifetime.ApplicationStopping.IsCancellationRequested; i++)
		{
			if (await store.HasProofAsync(ct))
			{
				Response.Headers["X-Approval"] = "true";
				break;
			}
			if (await schedules.HasChangeAsync(ct))
			{
				Response.Headers["X-Schedule-Change"] = "true";
				break;
			}
			var (assignment, refresh) = await store.AcquireAsync(ct);
			if (assignment is not null) return Ok(assignment);
			if (refresh)
			{
				Response.Headers["X-Refresh"] = "true";
				break;
			}
			await Task.Delay(1000, ct);
		}
		return NoContent();
	}

	[HttpPost("progress")]
	public Task<Receipt> Report(Progress progress, CancellationToken ct) => delivery.ReportAsync(progress, ct);
}
