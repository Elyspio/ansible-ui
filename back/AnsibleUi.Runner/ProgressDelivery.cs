using AnsibleUi.Abstractions.Models;

namespace AnsibleUi.Runner;

public sealed class ProgressDelivery(Journal journal, Func<Progress, Task<Receipt>> send)
{
	public async Task FlushAsync(CancellationTokenSource? job, CancellationToken ct)
	{
		if (job is null) journal.InterruptOrphans();
		var sequence = 0;
		while (journal.Next(sequence) is { } item)
		{
			ct.ThrowIfCancellationRequested();
			try
			{
				var receipt = await send(item);
				if (receipt.Cancel || receipt.Finished) job?.Cancel();
				if (receipt.Finished)
				{
					// The process may still write its last lines while handling cancellation.
					if (job is null) journal.Acknowledge(item.Id);
					return;
				}
				sequence = receipt.Next;
				if (item.Output is null) await Task.Delay(1500, ct);
			}
			catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
			{
				Console.Error.WriteLine($"Delivery paused ({e.GetType().Name}), retrying.");
				await Task.Delay(5000, ct);
			}
		}
	}
}
