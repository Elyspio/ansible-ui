using System.Text.Json;
using AnsibleUi.Abstractions.Exceptions;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using MongoDB.Driver;

namespace AnsibleUi.Adapters.MongoDB.Repositories;

public sealed class RunnerStore(IMongoDatabase database, IRealtimeNotifier notifier) : IRunnerQueue, IPublishedRepository, IRepositoryFiles
{
	public sealed record State(string Id, DateTime Updated, string Content, bool Refresh, bool Unapproved = false,
		PendingRevision? Pending = null, RevisionProof? Proof = null, bool Approving = false)
	{
		[global::MongoDB.Bson.Serialization.Attributes.BsonIgnore]
		public Publication Publication => JsonSerializer.Deserialize<Publication>(Content)!;
	}

	private sealed record Pulse(string Id, DateTime At);
	private readonly IMongoCollection<Pulse> _pulse = database.GetCollection<Pulse>("runner_heartbeat");

	public Task HeartbeatAsync(CancellationToken ct) =>
		_pulse.UpdateOneAsync(p => p.Id == "current", Builders<Pulse>.Update.CurrentDate(p => p.At),
			new UpdateOptions { IsUpsert = true }, ct);

	private readonly IMongoCollection<State> _state = database.GetCollection<State>("runner_state");
	public IMongoCollection<Run> Runs { get; } = database.GetCollection<Run>(RunRepository.CollectionName);

	public Task<bool> HasRunAsync(Guid id, CancellationToken ct) => Runs.Find(r => r.Id == id).AnyAsync(ct);

	public Task EnsureIndexAsync(CancellationToken ct) => Runs.Indexes.CreateManyAsync([
		new CreateIndexModel<Run>(Builders<Run>.IndexKeys.Ascending(r => r.ScheduleId).Descending(r => r.CreatedAt)),
		new CreateIndexModel<Run>(Builders<Run>.IndexKeys.Ascending(r => r.FinishedAt),
			new CreateIndexOptions<Run>
			{
				Name = "scheduled_history", ExpireAfter = TimeSpan.FromDays(90),
				PartialFilterExpression = Builders<Run>.Filter.Type(r => r.ScheduleId, global::MongoDB.Bson.BsonType.String)
			}),
		new CreateIndexModel<Run>(Builders<Run>.IndexKeys.Ascending(r => r.Active),
			new CreateIndexOptions<Run>
			{
				Name = "one_reserved_or_running", Unique = true,
				PartialFilterExpression = Builders<Run>.Filter.Eq(r => r.Active, true)
			})], cancellationToken: ct);

	public async Task<State> ReadAsync(CancellationToken ct)
	{
		var state = await _state.Find(x => x.Id == "current").FirstOrDefaultAsync(ct);
		// While a revision awaits approval the previous publication stays readable. JobSigner refuses new Runs.
		return state is { Content.Length: > 0 } ? state : throw new HttpException(503, "Waiting for Rebond");
	}

	public async Task<bool> RefreshAsync(CancellationToken ct) =>
		await _state.Find(x => x.Id == "current" && !x.Refresh).AnyAsync(ct) == false;

	public async Task RejectRevisionAsync(PendingRevision? pending, CancellationToken ct)
	{
		await _state.UpdateOneAsync(s => s.Id == "current", Builders<State>.Update.SetOnInsert(s => s.Content, "")
			.SetOnInsert(s => s.Updated, DateTime.UnixEpoch).SetOnInsert(s => s.Refresh, false).SetOnInsert(s => s.Unapproved, true),
			new UpdateOptions { IsUpsert = true }, ct);
		// The worker repeats or renews its request: a proof it has not taken yet must survive, even one submitted right now.
		var revision = pending?.Revision;
		var reset = await _state.UpdateOneAsync(s => s.Id == "current" && (s.Proof == null || s.Pending!.Revision != revision),
			Builders<State>.Update.Set(s => s.Unapproved, true).Set(s => s.Pending, pending)
				.Set(s => s.Proof, null).Set(s => s.Approving, false).Set(s => s.Refresh, false), cancellationToken: ct);
		if (reset.MatchedCount == 0)
			await _state.UpdateOneAsync(s => s.Id == "current",
				Builders<State>.Update.Set(s => s.Pending, pending).Set(s => s.Refresh, false), cancellationToken: ct);
		await notifier.RepositoryStatusChangedAsync(await GetStatusAsync(ct));
	}

	public async Task<PendingRevision?> GetPendingRevisionAsync(CancellationToken ct = default) =>
		(await _state.Find(s => s.Id == "current" && s.Unapproved).FirstOrDefaultAsync(ct))?.Pending;

	public async Task<RepositoryStatus> SubmitProofAsync(RevisionProof proof, CancellationToken ct = default)
	{
		var submitted = await _state.UpdateOneAsync(s => s.Id == "current" && s.Unapproved &&
			s.Pending!.Challenge == proof.Challenge && s.Pending.Expires > DateTime.UtcNow,
			Builders<State>.Update.Set(s => s.Proof, proof).Set(s => s.Approving, true), cancellationToken: ct);
		if (submitted.MatchedCount == 0) throw HttpException.Conflict("Approval request expired, review the current revision");
		var status = await GetStatusAsync(ct);
		await notifier.RepositoryStatusChangedAsync(status);
		return status;
	}

	public Task<bool> HasProofAsync(CancellationToken ct) =>
		_state.Find(s => s.Id == "current" && s.Proof != null).AnyAsync(ct);

	public async Task<RevisionProof?> TakeProofAsync(CancellationToken ct) =>
		(await _state.FindOneAndUpdateAsync(s => s.Id == "current" && s.Proof != null,
			Builders<State>.Update.Set(s => s.Proof, null), cancellationToken: ct))?.Proof;

	public async Task PublishAsync(Publication publication, CancellationToken ct)
	{
		var state = new State("current", DateTime.UtcNow, JsonSerializer.Serialize(publication), false);
		if (System.Text.Encoding.UTF8.GetByteCount(state.Content) > 15 * 1024 * 1024)
			throw new HttpException(413, "Publication exceeds 15 MiB");
		var previous = await _state.FindOneAndReplaceAsync(x => x.Id == state.Id, state, new FindOneAndReplaceOptions<State> { IsUpsert = true }, ct);
		if (previous is null || previous.Unapproved || previous.Publication.Snapshot.Revision != publication.Snapshot.Revision) await notifier.RepositoryChangedAsync(await GetStatusAsync(ct));
	}

	public async Task<bool> IsStaleAsync(DateTime updated, CancellationToken ct)
	{
		if (updated >= DateTime.UtcNow.AddMinutes(-5)) return false;
		var cutoff = DateTime.UtcNow.AddSeconds(-30);
		return !await Runs.Find(r => r.Active && r.Status == RunStatus.Running && r.LastContact >= cutoff).AnyAsync(ct);
	}

	public async Task<RepositoryStatus> GetStatusAsync(CancellationToken ct = default)
	{
		var state = await _state.Find(x => x.Id == "current").FirstOrDefaultAsync(ct);
		var pulse = await _pulse.Find(p => p.Id == "current").FirstOrDefaultAsync(ct);
		var initial = RepositoryStatus.Initial with { LastHeartbeatAt = pulse?.At };
		if (state is null) return initial;
		var sha = state.Content.Length > 0 ? state.Publication.Snapshot.Revision : null;
		var active = await Runs.Find(r => r.Active && r.Status == RunStatus.Running).Project<Run>(WithoutOutput).FirstOrDefaultAsync(ct);
		if (state.Unapproved)
			return initial with
			{
				Revision = sha, RemoteRevision = state.Pending?.Revision, LastSynchronizedAt = sha is null ? null : state.Updated,
				IsSynchronizing = state.Refresh, IsRunningPlaybook = active is not null, IsDegraded = true,
				Error = "Git revision pending approval", PendingRevision = state.Pending?.Revision, IsApproving = state.Approving
			};
		var stale = active is null ? state.Updated < DateTime.UtcNow.AddMinutes(-5) : active.LastContact < DateTime.UtcNow.AddSeconds(-30);
		return new(sha, sha, state.Updated, state.Updated, state.Refresh, active is not null, stale, stale ? "Publication or run progress is stale" : null, pulse?.At);
	}

	public async Task<RepositoryStatus> SynchronizeAsync(CancellationToken ct = default)
	{
		await _state.UpdateOneAsync(s => s.Id == "current", Builders<State>.Update.Set(s => s.Refresh, true), cancellationToken: ct);
		return await GetStatusAsync(ct);
	}

	public async Task<RepositorySnapshot> GetSnapshotAsync(CancellationToken ct = default) => (await ReadAsync(ct)).Publication.Snapshot;
	public async Task<Inventory> GetInventoryAsync(CancellationToken ct = default) => (await GetSnapshotAsync(ct)).Inventory;
	public async Task<string?> GetHostVarsAsync(string host, CancellationToken ct = default) =>
		(await ReadAsync(ct)).Publication.Files.FirstOrDefault(f => f.Path == $"inventory/host_vars/{host}/vars.yml" && !f.IsVault)?.Content;

	private async Task<List<RepositoryFile>> FilesAsync(string revision, CancellationToken ct)
	{
		var publication = (await ReadAsync(ct)).Publication;
		if (publication.Snapshot.Revision != revision) throw HttpException.Conflict("Publication changed");
		return publication.Files;
	}

	public async Task<IReadOnlyList<string>> ListFilesAsync(string revision, CancellationToken ct = default) =>
		(await FilesAsync(revision, ct)).Select(f => f.Path).ToArray();
	public async Task<RepositoryFile> ReadFileAsync(string revision, string path, CancellationToken ct = default) =>
		(await FilesAsync(revision, ct)).FirstOrDefault(f => f.Path == path) ?? throw HttpException.NotFound("Unknown file");

	private static readonly ProjectionDefinition<Run> WithoutOutput = Builders<Run>.Projection.Exclude(r => r.Output);

	public async Task<(Assignment?, bool)> AcquireAsync(CancellationToken ct)
	{
		var run = await Runs.Find(r => r.Active).Project<Run>(WithoutOutput).FirstOrDefaultAsync(ct);
		if (run is null)
		{
			// An unsuccessful refresh must not starve previously signed orders.
			if (await RefreshAsync(ct) && !await Runs.Find(r => r.Status == RunStatus.Queued &&
			    !r.Active && r.Authorization != null && r.Draft == null).AnyAsync(ct))
			{
				return (null, true);
			}
			try
			{
				run = await Runs.FindOneAndUpdateAsync(r => r.Status == RunStatus.Queued && !r.Active && r.Authorization != null && r.Draft == null,
					Builders<Run>.Update.Set(r => r.Active, true).Set(r => r.Attempt, Guid.NewGuid())
						.Set(r => r.LastContact, DateTime.UtcNow),
					new FindOneAndUpdateOptions<Run> { Sort = Builders<Run>.Sort.Ascending(r => r.CreatedAt), ReturnDocument = ReturnDocument.After }, ct);
			}
			catch (MongoCommandException ex) when (ex.Code == 11000) { return (null, false); }
		}
		return (run is null ? null : new Assignment(run.Id, run.Attempt!.Value, run.Authorization!), false);
	}

	public async Task<Run?> ReadAttemptAsync(Progress item, bool withOutput, CancellationToken ct)
	{
		var query = Runs.Find(r => r.Id == item.Id && r.Attempt == item.Attempt);
		return await (withOutput ? query : query.Project<Run>(WithoutOutput)).FirstOrDefaultAsync(ct);
	}

	private static FindOneAndUpdateOptions<Run> After() => new()
	{
		ReturnDocument = ReturnDocument.After, Projection = WithoutOutput
	};

	public async Task<Run?> StartAsync(Progress item, CancellationToken ct) =>
		await Runs.FindOneAndUpdateAsync(r => r.Id == item.Id && r.Attempt == item.Attempt &&
			r.Active && r.Status == RunStatus.Queued && !r.CancelRequested && r.NextSequence == 0,
			Builders<Run>.Update.Set(r => r.Status, RunStatus.Running).Set(r => r.StartedAt, DateTime.UtcNow)
				.Set(r => r.LastContact, DateTime.UtcNow), After(), ct);

	public async Task<Run?> SaveAsync(Progress item, RunStatus? terminal, List<HostRecap>? recap, CancellationToken ct)
	{
		var update = Builders<Run>.Update.Set(r => r.LastContact, DateTime.UtcNow);
		if (item.Output is { } chunk)
			update = update.Push(r => r.Output, chunk + string.Concat(item.Rest ?? [])).Inc(r => r.NextSequence, 1 + (item.Rest?.Count ?? 0));
		if (terminal is { } status)
			update = update.Set(r => r.Active, false).Set(r => r.Status, status).Set(r => r.ExitCode, item.Abort ? -3 : item.ExitCode)
				.Set(r => r.Recap, recap!).Set(r => r.FinishedAt, DateTime.UtcNow);
		return await Runs.FindOneAndUpdateAsync(r => r.Id == item.Id && r.Attempt == item.Attempt &&
			r.Active && (item.Abort || r.NextSequence == item.Sequence), update, After(), ct);
	}
}
