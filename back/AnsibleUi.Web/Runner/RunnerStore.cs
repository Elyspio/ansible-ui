using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using AnsibleUi.Abstractions.Exceptions;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using MongoDB.Driver;

namespace AnsibleUi.Web.Runner;

public interface IJobSigner
{
	Task AuthorizeAsync(Run run, ClaimsPrincipal user, CancellationToken ct);
}

public sealed class JobSigner(IConfiguration config, RunnerStore store) : IJobSigner
{
	public async Task AuthorizeAsync(Run run, ClaimsPrincipal user, CancellationToken ct)
	{
		var subject = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");
		if (string.IsNullOrEmpty(subject) || subject != config["Runner:Subject"])
			throw HttpException.Forbidden("Operator not authorized");
		var state = await store.ReadAsync(ct);
		var snapshot = state.Publication.Snapshot;
		if (state.Updated < DateTime.UtcNow.AddMinutes(-5) || !snapshot.Playbooks.Any(p => p.Path == run.Playbook))
			throw HttpException.Conflict("Refresh the published playbooks on the Rebond");
		using var key = ECDsa.Create();
		key.ImportFromPem(File.ReadAllText(config["Runner:SigningKeyPath"] ?? throw new InvalidOperationException()));
		run.Revision = snapshot.Revision;
		run.Authorization = SignedJob.Sign(new Manifest(run.Id, config["Runner:Audience"] ?? throw new InvalidOperationException(),
			config["Auth:Authority"]!, subject, snapshot.Revision, run.Playbook, run.Options, DateTimeOffset.UtcNow.AddMinutes(30)), key);
	}
}

public sealed class RunnerStore(IMongoDatabase database, IRealtimeNotifier notifier) : IRepositorySynchronizer, IRepositoryFiles
{
	public sealed record State(string Id, DateTime Updated, string Content, bool Refresh)
	{
		[MongoDB.Bson.Serialization.Attributes.BsonIgnore]
		public Publication Publication => JsonSerializer.Deserialize<Publication>(Content)!;
	}

	private readonly IMongoCollection<State> _state = database.GetCollection<State>("runner_state");
	public IMongoCollection<Run> Runs { get; } = database.GetCollection<Run>("runner_runs_v2");

	public Task EnsureIndexAsync(CancellationToken ct) => Runs.Indexes.CreateOneAsync(
		new CreateIndexModel<Run>(Builders<Run>.IndexKeys.Ascending(r => r.Active),
			new CreateIndexOptions<Run>
			{
				Name = "one_reserved_or_running", Unique = true,
				PartialFilterExpression = Builders<Run>.Filter.Eq(r => r.Active, true)
			}), cancellationToken: ct);

	public async Task<State> ReadAsync(CancellationToken ct) =>
		await _state.Find(x => x.Id == "current").FirstOrDefaultAsync(ct) ?? throw new HttpException(503, "Waiting for Rebond");

	public async Task<bool> RefreshAsync(CancellationToken ct) =>
		await _state.Find(x => x.Id == "current" && !x.Refresh).AnyAsync(ct) == false;

	public async Task PublishAsync(Publication publication, CancellationToken ct)
	{
		var state = new State("current", DateTime.UtcNow, JsonSerializer.Serialize(publication), false);
		await _state.ReplaceOneAsync(x => x.Id == state.Id, state, new ReplaceOptions { IsUpsert = true }, ct);
		await notifier.RepositoryChangedAsync(await GetStatusAsync(ct));
	}

	public async Task<RepositoryStatus> GetStatusAsync(CancellationToken ct = default)
	{
		var state = await _state.Find(x => x.Id == "current").FirstOrDefaultAsync(ct);
		if (state is null) return RepositoryStatus.Initial;
		var sha = state.Publication.Snapshot.Revision;
		var active = await Runs.Find(r => r.Status == RunStatus.Running).FirstOrDefaultAsync(ct);
		var stale = active is null ? state.Updated < DateTime.UtcNow.AddMinutes(-5) : active.LastContact < DateTime.UtcNow.AddSeconds(-30);
		return new(sha, sha, state.Updated, state.Updated, state.Refresh, active is not null, stale, stale ? "Rebond offline" : null);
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

	public Task<int> ExecutePlaybookAsync(string playbook, RunOptions options, string? workingDirectory, Func<string, Task> onOutput, CancellationToken ct) =>
		throw new NotSupportedException("Execution is restricted to the Rebond");
	public Task ClearStaleRunActivityAsync(CancellationToken ct = default) => throw new NotSupportedException();
}
