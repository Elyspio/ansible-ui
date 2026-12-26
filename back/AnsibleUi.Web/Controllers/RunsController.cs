using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using AnsibleUi.Core.Services;
using AnsibleUi.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AnsibleUi.Web.Controllers;

[ApiController]
[Authorize]
[Route("api/runs")]
public sealed class RunsController(IRunRepository repository, RunLauncher launcher, Runner.IJobSigner signer) : ControllerBase
{
	[HttpPost]
	public async Task<IActionResult> Submit(SubmitRunRequest request, CancellationToken ct)
	{
		if (string.IsNullOrWhiteSpace(request.Playbook))
			return BadRequest(new { error = "Playbook is required" });

		return await SubmitAsync(request.Playbook, new RunOptions { Limit = request.Limit, Check = request.Check, Diff = request.Diff }, request.Id, ct);
	}

	private async Task<IActionResult> SubmitAsync(string playbook, RunOptions options, Guid? id, CancellationToken ct)
	{
		if (id == Guid.Empty) return BadRequest(new { error = "Invalid run id" });
		var run = await launcher.SubmitAsync(
			new Run { Id = id ?? Guid.CreateVersion7(), Playbook = playbook, Options = options, RequestedBy = UserClaims.Name(User) },
			UserClaims.Subject(User), ct, job => signer.AuthorizeAsync(job, User, ct));
		return CreatedAtAction(nameof(Get), new { id = run.Id }, run);
	}

	[HttpGet]
	public async Task<IActionResult> List([FromQuery] int skip = 0, [FromQuery] int take = 25, CancellationToken ct = default)
	{
		return Ok(await repository.ListAsync(skip, int.Clamp(take, 1, 100), ct));
	}

	[HttpGet("{id:guid}")]
	public async Task<IActionResult> Get(Guid id, CancellationToken ct)
	{
		var run = await repository.GetAsync(id, ct);
		return run is null ? NotFound() : Ok(run);
	}

	[HttpPost("{id:guid}/cancel")]
	public async Task<IActionResult> Cancel(Guid id, CancellationToken ct)
	{
		await launcher.CancelAsync(id, ct);
		return NoContent();
	}

	/// <summary>Submits a new Run from persisted options; historical draft runs cannot be repeated.</summary>
	[HttpPost("{id:guid}/repeat")]
	public async Task<IActionResult> Repeat(Guid id, SubmitRunRequest expected, CancellationToken ct)
	{
		var original = await repository.GetAsync(id, ct);
		if (original is null) return NotFound();
		if (original.Draft is not null)
			return Forbid();
		if (expected.Playbook != original.Playbook || expected.Limit != original.Options.Limit ||
		    expected.Check != original.Options.Check || expected.Diff != original.Options.Diff)
			return Conflict(new { error = "Run settings changed. Reload before repeating." });
		return await SubmitAsync(original.Playbook, original.Options, expected.Id, ct);
	}

	/// <param name="Id">One per submission intent, kept when the browser retries. Absent from older frontends.</param>
	public sealed record SubmitRunRequest(string Playbook, string? Limit, bool Check, bool Diff, Guid? Id = null);
}
