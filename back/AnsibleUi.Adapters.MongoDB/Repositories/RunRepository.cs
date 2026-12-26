using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using MongoDB.Driver;

namespace AnsibleUi.Adapters.MongoDB.Repositories;

public sealed class RunRepository(IMongoDatabase database) : IRunRepository
{
	private readonly IMongoCollection<Run> _history = database.GetCollection<Run>("runs");
	internal const string CollectionName = "runner_runs_v2";
	private readonly IMongoCollection<Run> _runs = database.GetCollection<Run>(CollectionName);

	public async Task<bool> InsertAsync(Run run, CancellationToken ct = default)
	{
		try
		{
			await _runs.InsertOneAsync(run, cancellationToken: ct);
			return true;
		}
		catch (MongoWriteException e) when (e.WriteError.Category == ServerErrorCategory.DuplicateKey)
		{
			return false;
		}
	}

	public async Task<Run?> GetAsync(Guid id, CancellationToken ct = default)
	{
		return await _runs.Find(r => r.Id == id).FirstOrDefaultAsync(ct) ?? await _history.Find(r => r.Id == id).FirstOrDefaultAsync(ct);
	}

	public async Task<IReadOnlyList<Run>> ListAsync(int skip, int take, CancellationToken ct = default)
	{
		return await _runs.Aggregate().UnionWith(_history)
			.SortByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
			.Skip(skip)
			.Limit(take)
			.Project<Run>(Builders<Run>.Projection.Exclude(r => r.Output))
			.ToListAsync(ct);
	}

	public Task SetStatusAsync(Guid id, RunStatus status, DateTime? startedAt = null, DateTime? finishedAt = null, int? exitCode = null, CancellationToken ct = default)
	{
		var update = Builders<Run>.Update.Set(r => r.Status, status);
		if (startedAt is not null)
			update = update.Set(r => r.StartedAt, startedAt);
		if (finishedAt is not null)
			update = update.Set(r => r.FinishedAt, finishedAt);
		if (exitCode is not null)
			update = update.Set(r => r.ExitCode, exitCode);
		return _runs.UpdateOneAsync(r => r.Id == id, update, cancellationToken: ct);
	}

	public Task AppendOutputAsync(Guid id, string chunk, CancellationToken ct = default)
	{
		return _runs.UpdateOneAsync(r => r.Id == id,
			Builders<Run>.Update.Push(r => r.Output, chunk), cancellationToken: ct);
	}

	public Task SetRecapAsync(Guid id, IReadOnlyList<HostRecap> recap, CancellationToken ct = default)
	{
		return _runs.UpdateOneAsync(r => r.Id == id,
			Builders<Run>.Update.Set(r => r.Recap, recap.ToList()), cancellationToken: ct);
	}

	public Task<bool> HasPendingAsync(CancellationToken ct = default)
	{
		return _runs.Find(r => r.Status == RunStatus.Queued || r.Status == RunStatus.Running).Limit(1).AnyAsync(ct);
	}

	public async Task<Run?> ClaimNextQueuedAsync(DateTime startedAt, CancellationToken ct = default)
	{
		return await _runs.FindOneAndUpdateAsync<Run>(
			r => r.Status == RunStatus.Queued,
			Builders<Run>.Update
				.Set(r => r.Status, RunStatus.Running)
				.Set(r => r.StartedAt, startedAt),
			new FindOneAndUpdateOptions<Run>
			{
				Sort = Builders<Run>.Sort.Ascending(r => r.CreatedAt),
				ReturnDocument = ReturnDocument.After
			},
			ct);
	}

	public async Task<bool> CancelQueuedAsync(Guid id, DateTime finishedAt, CancellationToken ct = default)
	{
		var result = await _runs.UpdateOneAsync(
			r => r.Id == id && r.Status == RunStatus.Queued,
			Builders<Run>.Update
				.Set(r => r.Status, RunStatus.Canceled)
				.Set(r => r.Active, false)
				.Set(r => r.FinishedAt, finishedAt),
			cancellationToken: ct);
		return result.ModifiedCount == 1;
	}

	public async Task<bool> RequestCancelAsync(Guid id, CancellationToken ct = default)
	{
		var result = await _runs.UpdateOneAsync(
			r => r.Id == id && r.Status == RunStatus.Running,
			Builders<Run>.Update.Set(r => r.CancelRequested, true),
			cancellationToken: ct);
		return result.MatchedCount == 1;
	}

	public Task<bool> IsCancelRequestedAsync(Guid id, CancellationToken ct = default)
	{
		return _runs.Find(r => r.Id == id && r.CancelRequested).Limit(1).AnyAsync(ct);
	}

	public async Task<IReadOnlyList<Run>> InterruptRunningAsync(string message, DateTime finishedAt, CancellationToken ct = default)
	{
		var running = await _runs.Find(r => r.Status == RunStatus.Running)
			.Project<Run>(Builders<Run>.Projection.Exclude(r => r.Output))
			.ToListAsync(ct);
		var interrupted = new List<Run>();
		foreach (var run in running)
		{
			var result = await _runs.UpdateOneAsync(
				r => r.Id == run.Id && r.Status == RunStatus.Running,
				Builders<Run>.Update
					.Set(r => r.Status, RunStatus.Interrupted)
					.Set(r => r.FinishedAt, finishedAt)
					.Push(r => r.Output, message),
				cancellationToken: ct);
			if (result.ModifiedCount == 0) continue;
			run.Status = RunStatus.Interrupted;
			run.FinishedAt = finishedAt;
			interrupted.Add(run);
		}
		return interrupted;
	}
}
