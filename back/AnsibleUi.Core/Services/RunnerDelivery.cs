using AnsibleUi.Abstractions.Exceptions;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;

namespace AnsibleUi.Core.Services;

public sealed class RunnerDelivery(IRunnerQueue store, IRealtimeNotifier notifier)
{
	public async Task<Receipt> ReportAsync(Progress item, CancellationToken ct)
	{
		if (item.Sequence < 0 || item.Rest is { Count: > 511 } || (item.Rest != null && item.Output == null) ||
		    (item.Start && (item.Sequence != 0 || item.Abort)) ||
		    ((item.Start || item.Abort) && (item.Output != null || item.ExitCode != null)) ||
		    (item.Output != null && item.ExitCode != null))
			throw HttpException.BadRequest("Invalid progress");

		if (item.Start && await store.StartAsync(item, ct) is { } started)
		{
			await notifier.RunChangedAsync(started);
			return new(false, false, 0, Started: true);
		}

		var run = await store.ReadAttemptAsync(item, item.ExitCode.HasValue || item.Abort, ct);
		// An attempt missing after database recovery must never start or block local delivery.
		if (run is null || !run.Active) return new(true, true, run?.NextSequence ?? 0);
		if (item.Start || (!item.Abort && run.NextSequence != item.Sequence))
			return new(run.CancelRequested, false, run.NextSequence);

		RunStatus? terminal = item.Abort ? RunStatus.Interrupted : item.ExitCode switch
		{
			null => null, -2 => RunStatus.Canceled, -3 => RunStatus.Interrupted,
			0 => RunStatus.Succeeded, _ => RunStatus.Failed
		};
		// A validation failure can produce diagnostics before Start. Never accept success in that state.
		if (run.Status == RunStatus.Queued && terminal == RunStatus.Succeeded) terminal = RunStatus.Interrupted;
		var recap = terminal is null ? null : RecapParser.Parse(string.Concat(run.Output)).ToList();
		var saved = await store.SaveAsync(item, terminal, recap, ct);
		if (saved is null)
		{
			var current = await store.ReadAttemptAsync(item, false, ct);
			return new(current?.CancelRequested ?? true, current?.Active != true, current?.NextSequence ?? 0);
		}
		if (item.Output is not null)
			await notifier.RunOutputAsync(saved.Id, item.Output + string.Concat(item.Rest ?? []), item.Sequence, saved.NextSequence - item.Sequence);
		if (terminal != null) await notifier.RunChangedAsync(saved);
		return new(saved.CancelRequested, !saved.Active, saved.NextSequence);
	}
}
