using AnsibleUi.Abstractions.Exceptions;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
namespace AnsibleUi.Core.Services;

public sealed class RunLauncher(IRunRepository repository, IRealtimeNotifier notifier)
{
	public async Task<Run> SubmitAsync(string playbook, RunOptions options, string requestedBy, CancellationToken ct, Func<Run, Task> authorize)
	{
		var run = new Run { Playbook = playbook, Options = options, RequestedBy = requestedBy };
		await authorize(run);
		await repository.InsertAsync(run, ct);
		await notifier.RunChangedAsync(run);
		return run;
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
