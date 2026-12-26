using System.Text.Json;
using AnsibleUi.Abstractions.Exceptions;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
namespace AnsibleUi.Core.Services;

public sealed class RunLauncher(IRunRepository repository, IRealtimeNotifier notifier)
{
	/// <param name="run">
	///     The browser chooses its id and repeats it when the answer was lost with an API replica. The Run already
	///     queued under that id is then returned instead of a second one.
	/// </param>
	public async Task<Run> SubmitAsync(Run run, string? subject, CancellationToken ct, Func<Run, Task> authorize)
	{
		if (await repository.GetAsync(run.Id, ct) is { } queued) return Repeated(queued, run, subject);
		await authorize(run);
		if (!await repository.InsertAsync(run, ct))
			return Repeated((await repository.GetAsync(run.Id, ct))!, run, subject);
		await notifier.RunChangedAsync(run);
		return run;
	}

	/// <summary>The owner is the subject the API signed, not the display name.</summary>
	private static Run Repeated(Run queued, Run submitted, string? subject)
	{
		var owner = queued.Authorization is { } job ? JsonSerializer.Deserialize<Manifest>(job.Payload)?.Subject : null;
		if (string.IsNullOrEmpty(owner) || owner != subject || queued.Playbook != submitted.Playbook || queued.Options != submitted.Options)
			throw HttpException.Conflict($"Run {queued.Id} already exists with other settings");
		return queued;
	}

	public async Task CancelAsync(Guid id, CancellationToken ct = default)
	{
		if (await repository.CancelQueuedAsync(id, DateTime.UtcNow, ct))
		{
			if (await repository.GetAsync(id, ct) is { } canceled)
				await notifier.RunChangedAsync(canceled);
			return;
		}

		// The runner picks up cancellation on its next heartbeat.
		if (await repository.RequestCancelAsync(id, ct))
			return;

		var run = await repository.GetAsync(id, ct) ?? throw HttpException.NotFound($"Run {id} not found");
		throw HttpException.Conflict($"Run {id} is {run.Status}; only Queued or Running runs can be canceled");
	}

}
