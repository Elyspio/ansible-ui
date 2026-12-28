using AnsibleUi.Abstractions.Models;
using AnsibleUi.Adapters.MongoDB.Repositories;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AnsibleUi.Web.Runner;

[ApiController, Authorize, Route("api/schedules")]
public sealed class SchedulesController(ScheduleStore schedules) : ControllerBase
{
	[HttpGet]
	public Task<ScheduleStore.Overview> List(CancellationToken ct) => schedules.ListAsync(ct);

	/// <summary>Relays a creation, an edit or a deletion signed with a passkey. The Rebond verifies it, then applies it.</summary>
	[HttpPost("changes")]
	public async Task<IActionResult> Submit(SignedScheduleChange change, CancellationToken ct)
	{
		await schedules.SubmitChangeAsync(change, ct);
		return Accepted();
	}

	public sealed record Change(bool Paused);

	[HttpPut("{id}")]
	public async Task<IActionResult> ChangePause(string id, Change change, CancellationToken ct)
	{
		if (!(await schedules.ListProfilesAsync(ct)).Any(p => p.Id == id)) return NotFound();
		await schedules.PauseAsync(id, change.Paused, ct);
		return NoContent();
	}
}
