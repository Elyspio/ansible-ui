using System.Net.Http.Json;
using System.Text.Json;
using AnsibleUi.Abstractions.Models;

namespace AnsibleUi.Runner;

public sealed class RunScheduler(Func<ScheduleState> read, string audience, HttpClient http, TimeProvider clock)
{
	private readonly Dictionary<string, Guid> _submitted = [];
	private string? _reported;
	private DateTimeOffset _nextReport;

	public async Task TickAsync(CancellationToken ct)
	{
		// One budget for the entire scan. Slow or incompatible replicas cannot starve acquire.
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
		timeout.CancelAfter(TimeSpan.FromSeconds(5));
		var state = read();
		try
		{
			// The API only signs for schedules it knows.
			if (!await ReportAsync(state, timeout.Token)) return;
			foreach (var profile in state.Profiles)
			{
				var now = clock.GetUtcNow();
				var slot = profile.Slot(now);
				if (now >= slot.AddMinutes(30)) continue;
				var id = profile.RunId(audience, slot);
				if (_submitted.GetValueOrDefault(profile.Id) == id) continue;
				using var result = await http.PostAsJsonAsync("scheduled", new ScheduleRequest(profile, id), timeout.Token);
				if (result.IsSuccessStatusCode) _submitted[profile.Id] = id;
				else Console.Error.WriteLine($"Schedule {profile.Id} unavailable ({result.StatusCode}).");
			}
		}
		catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
		{
			Console.Error.WriteLine($"Schedules unavailable ({ex.GetType().Name}).");
		}
	}

	/// <summary>Reports every change at once, and the same state again regularly in case the database was restored.</summary>
	private async Task<bool> ReportAsync(ScheduleState state, CancellationToken ct)
	{
		var content = JsonSerializer.Serialize(state);
		var now = clock.GetUtcNow();
		if (content == _reported && now < _nextReport) return true;
		using var result = await http.PostAsJsonAsync("schedules", state, ct);
		if (!result.IsSuccessStatusCode)
		{
			Console.Error.WriteLine($"Schedules not reported ({result.StatusCode}).");
			return false;
		}
		_reported = content;
		_nextReport = now.AddMinutes(2);
		return true;
	}
}
