using System.Text.Json;
using AnsibleUi.Abstractions.Exceptions;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using MongoDB.Driver;

namespace AnsibleUi.Adapters.MongoDB.Repositories;

public sealed class ScheduleStore(IMongoDatabase database, RunnerStore runner, IRealtimeNotifier notifier)
{
	public sealed record Control(string Id, bool Paused, DateTime? SkippedAt, string? Reason, DateTime? ActivatedAt);
	public sealed record Summary(Guid Id, DateTime CreatedAt, RunStatus Status);
	public sealed record ScheduleView(ScheduleProfile Profile, bool Paused, DateTimeOffset Next,
		string? Blocked, DateTime? SkippedAt, string? Reason, List<Summary> History, bool Overdue);

	/// <param name="Changing">A signed change waits for the Rebond.</param>
	public sealed record Overview(List<ScheduleView> Schedules, long Version, ScheduleEditing? Editing, ScheduleOutcome? Outcome, bool Changing);

	private sealed record Report(string Id, string? Content, SignedScheduleChange? Change = null, DateTime? SubmittedAt = null)
	{
		[global::MongoDB.Bson.Serialization.Attributes.BsonIgnore]
		public ScheduleState? State => Content is null ? null : JsonSerializer.Deserialize<ScheduleState>(Content);
	}

	private readonly IMongoCollection<Report> _report = database.GetCollection<Report>("schedule_state");

	private Task<Report?> ReadReportAsync(CancellationToken ct) => _report.Find(r => r.Id == "current").FirstOrDefaultAsync(ct)!;

	public async Task<ScheduleProfile[]> ListProfilesAsync(CancellationToken ct) => (await ReadReportAsync(ct))?.State?.Profiles ?? [];

	/// <summary>Records the schedules the Rebond decided. A change submitted meanwhile must survive.</summary>
	public async Task ReportAsync(ScheduleState state, CancellationToken ct)
	{
		var content = JsonSerializer.Serialize(state);
		var previous = await _report.FindOneAndUpdateAsync(r => r.Id == "current", Builders<Report>.Update.Set(r => r.Content, content),
			new FindOneAndUpdateOptions<Report> { IsUpsert = true }, ct);
		if (previous?.Content == content) return;
		var known = previous?.State?.Profiles ?? [];
		foreach (var profile in state.Profiles.Except(known)) await ActivateAsync(profile.Id, ct);
		// A schedule created later under the same name must not start paused.
		var ids = state.Profiles.Select(p => p.Id).ToList();
		await _controls.DeleteManyAsync(c => !ids.Contains(c.Id), ct);
		await notifier.RepositoryStatusChangedAsync(await runner.GetStatusAsync(ct));
	}

	/// <summary>Relays a signed change. Only the Rebond verifies it.</summary>
	public async Task SubmitChangeAsync(SignedScheduleChange change, CancellationToken ct)
	{
		if ((await ReadReportAsync(ct))?.State?.Editing is null) throw HttpException.Conflict("The Rebond accepts no schedule change");
		var expired = DateTime.UtcNow - ScheduleChange.Lifetime;
		var submitted = await _report.UpdateOneAsync(r => r.Id == "current" && (r.Change == null || r.SubmittedAt <= expired),
			Builders<Report>.Update.Set(r => r.Change, change).Set(r => r.SubmittedAt, DateTime.UtcNow), cancellationToken: ct);
		if (submitted.MatchedCount == 0) throw HttpException.Conflict("Another change is waiting for the Rebond");
	}

	public Task<bool> HasChangeAsync(CancellationToken ct)
	{
		var expired = DateTime.UtcNow - ScheduleChange.Lifetime;
		return _report.Find(r => r.Id == "current" && r.Change != null && r.SubmittedAt > expired).AnyAsync(ct);
	}

	/// <summary>Hands the submitted change over once.</summary>
	public async Task<SignedScheduleChange?> TakeChangeAsync(CancellationToken ct) =>
		(await _report.FindOneAndUpdateAsync(r => r.Id == "current" && r.Change != null,
			Builders<Report>.Update.Set(r => r.Change, null), cancellationToken: ct))?.Change;

	private readonly IMongoCollection<Control> _controls = database.GetCollection<Control>("schedule_controls");

	public async Task<Control?> ReadAsync(string id, CancellationToken ct) =>
		await _controls.Find(c => c.Id == id).FirstOrDefaultAsync(ct);

	public Task PauseAsync(string id, bool paused, CancellationToken ct)
	{
		var update = Builders<Control>.Update.Set(c => c.Paused, paused);
		if (!paused) update = update.CurrentDate(c => c.ActivatedAt);
		return _controls.UpdateOneAsync(c => c.Id == id, update, new UpdateOptions { IsUpsert = true }, ct);
	}

	private Task ActivateAsync(string id, CancellationToken ct) =>
		_controls.UpdateOneAsync(c => c.Id == id, Builders<Control>.Update.CurrentDate(c => c.ActivatedAt)
			.Unset(c => c.SkippedAt).Unset(c => c.Reason), new UpdateOptions { IsUpsert = true }, ct);

	public Task ClearSkipAsync(string id, DateTimeOffset slot, CancellationToken ct) =>
		_controls.UpdateOneAsync(c => c.Id == id && c.SkippedAt == slot.UtcDateTime,
			Builders<Control>.Update.Unset(c => c.SkippedAt).Unset(c => c.Reason), cancellationToken: ct);

	public Task SkipAsync(string id, DateTimeOffset slot, string reason, CancellationToken ct) =>
		_controls.UpdateOneAsync(c => c.Id == id, Builders<Control>.Update.Set(c => c.SkippedAt, slot.UtcDateTime)
			.Set(c => c.Reason, reason), new UpdateOptions { IsUpsert = true }, ct);

	public static string? Blocked(ScheduleProfile p, RepositorySnapshot snapshot, bool unapproved, bool stale) =>
		unapproved ? "Revision awaiting approval" : stale ? "Publication is stale" :
		!snapshot.Playbooks.Any(b => b.Path == p.Playbook) ? "Playbook unavailable" : null;

	public async Task<Overview> ListAsync(CancellationToken ct)
	{
		var report = await ReadReportAsync(ct);
		var current = report?.State;
		var state = await runner.ReadAsync(ct);
		var publication = state.Publication;
		var stale = await runner.IsStaleAsync(state.Updated, ct);
		var now = DateTimeOffset.UtcNow;
		var result = new List<ScheduleView>();
		foreach (var p in current?.Profiles ?? [])
		{
			var control = await ReadAsync(p.Id, ct);
			var paused = control?.Paused == true;
			var cutoff = now.AddHours(-2 * p.EveryHours).UtcDateTime;
			var history = await runner.Runs.Find(r => r.ScheduleId == p.Id)
				.SortByDescending(r => r.CreatedAt).Limit(12)
				.Project(r => new Summary(r.Id, r.CreatedAt, r.Status)).ToListAsync(ct);
			var overdue = !paused && control?.ActivatedAt <= cutoff && !await runner.Runs.Find(r => r.ScheduleId == p.Id &&
				r.Status == RunStatus.Succeeded && r.FinishedAt >= cutoff).AnyAsync(ct);
			var skipped = control?.SkippedAt;
			var reason = control?.Reason;
			var closed = p.Slot(now.AddMinutes(-30)).UtcDateTime;
			if (skipped > closed && reason != "Paused") skipped = null;
			// A busy or disconnected Rebond cannot report a missed window.
			if (!paused && control?.ActivatedAt <= closed && (skipped is null || skipped < closed) &&
			    !history.Any(h => h.CreatedAt >= closed && h.CreatedAt < closed.AddMinutes(30)))
			{
				skipped = closed;
				reason = "No submission within 30 minutes";
			}
			result.Add(new(p, paused, p.Slot(now).AddHours(p.EveryHours),
				Blocked(p, publication.Snapshot, state.Unapproved, stale), skipped, reason, history, overdue));
		}
		var changing = report?.Change is not null && report.SubmittedAt > DateTime.UtcNow - ScheduleChange.Lifetime;
		return new(result, current?.Version ?? 0, current?.Editing, current?.Outcome, changing);
	}
}
