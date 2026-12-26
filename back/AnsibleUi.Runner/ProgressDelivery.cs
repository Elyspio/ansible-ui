using System.Net;
using AnsibleUi.Abstractions.Models;

namespace AnsibleUi.Runner;

public sealed class ProgressDelivery(Journal journal, Func<Progress, Task<Receipt>> send, TimeProvider clock)
{
	/// <summary>
	///     Asks for the permission to execute, again when an API replica died with the request. Repeating is safe:
	///     the API grants a Start once, so an answer lost after the grant comes back as not started.
	/// </summary>
	/// <param name="validate">Runs before each repetition: upstream may have moved during the outage.</param>
	public async Task<Receipt> StartAsync(Guid id, Guid attempt, DateTimeOffset expires, Func<Task> validate, CancellationToken ct)
	{
		while (true)
		{
			try { return await send(new(id, attempt, 0, Start: true)); }
			catch (Exception e) when (!ct.IsCancellationRequested && clock.GetUtcNow() < expires &&
				e is HttpRequestException { StatusCode: null or >= HttpStatusCode.InternalServerError } or TaskCanceledException)
			{
				Console.Error.WriteLine($"Start paused ({e.GetType().Name}), retrying.");
				await Task.Delay(TimeSpan.FromSeconds(2), clock, ct);
			}
			await validate();
		}
	}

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
