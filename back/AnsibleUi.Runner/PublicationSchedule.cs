using AnsibleUi.Abstractions.Models;

namespace AnsibleUi.Runner;

/// <summary>Single runner loop. Refresh requests from the API cannot override the retry delay.</summary>
public sealed class PublicationSchedule(TimeProvider clock)
{
	private DateTimeOffset _next;
	private DateTimeOffset _collected;
	private Publication? _cached;
	private int _failures;

	/// <param name="force">An approval decision must not wait for the retry delay of an earlier failure.</param>
	public bool RequestRefresh(bool force = false)
	{
		if (_failures != 0 && !force) return false;
		_cached = null;
		_next = DateTimeOffset.MinValue;
		return true;
	}

	public async Task TryPublishAsync(Func<Task<string>> synchronize, Func<string, Task<Publication>> collect,
		Func<Publication, Task> publish, CancellationToken ct)
	{
		if (clock.GetUtcNow() < _next) return;
		try
		{
			// Check the pin on every publication, even when reusing inventory and Git blobs.
			var revision = await synchronize();
			if (_cached is null || _cached.Snapshot.Revision != revision ||
			    clock.GetUtcNow() - _collected >= TimeSpan.FromMinutes(20))
			{
				_cached = await collect(revision);
				_collected = clock.GetUtcNow();
			}
			await publish(_cached);
			_failures = 0;
			_next = clock.GetUtcNow().AddMinutes(2);
		}
		catch (UnapprovedRevisionException) when (!ct.IsCancellationRequested)
		{
			// Keep the normal pace: upstream may move again while the operator reviews.
			_failures = 0;
			_next = clock.GetUtcNow().AddMinutes(2);
		}
		catch (Exception ex) when (!ct.IsCancellationRequested)
		{
			// Keep polling for signed jobs. Execution independently checks Git and local policy.
			_failures = Math.Min(5, _failures + 1);
			var seconds = 30 << (_failures - 1);
			_next = clock.GetUtcNow().AddSeconds(seconds);
			Console.Error.WriteLine($"Publication failed ({ex.GetType().Name}), retry in {seconds}s.");
		}
	}
}
