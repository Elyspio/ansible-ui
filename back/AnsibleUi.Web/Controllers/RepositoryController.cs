using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AnsibleUi.Web.Controllers;

[ApiController]
[Authorize]
[Route("api/repository")]
public sealed class RepositoryController(IPublishedRepository synchronizer) : ControllerBase
{
	[HttpGet("status")]
	public async Task<IActionResult> GetStatus(CancellationToken ct)
	{
		return Ok(await synchronizer.GetStatusAsync(ct));
	}

	[HttpPost("synchronize")]
	public async Task<IActionResult> Synchronize(CancellationToken ct)
	{
		return Ok(await synchronizer.SynchronizeAsync(ct));
	}

	[HttpGet("pending")]
	public async Task<IActionResult> GetPending(CancellationToken ct)
	{
		return Ok(await synchronizer.GetPendingRevisionAsync(ct));
	}

	/// <summary>Relays the operator's passkey proof. The Rebond verifies it before using the revision.</summary>
	[HttpPost("approve")]
	public async Task<IActionResult> Approve(RevisionProof proof, CancellationToken ct)
	{
		return Accepted(await synchronizer.SubmitProofAsync(proof, ct));
	}
}
