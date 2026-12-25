using System.Text.Json;
using AnsibleUi.Abstractions.Interfaces;
using AnsibleUi.Abstractions.Models;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AnsibleUi.Adapters.MongoDB.Repositories;

/// <summary>
///     Two documents of the <c>repository</c> collection: <c>status</c>, updated with optimistic
///     concurrency on a version, and <c>snapshot</c>. Payloads are stored as JSON so the shared models
///     need no BSON mapping.
/// </summary>
public sealed class RepositoryStateStore(IMongoDatabase database) : IRepositoryStateStore
{
	private const string StatusId = "status";
	private const string SnapshotId = "snapshot";
	private const int DuplicateKey = 11000;

	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

	private readonly IMongoCollection<BsonDocument> _state = database.GetCollection<BsonDocument>("repository");

	public async Task<RepositoryStatus> GetStatusAsync(CancellationToken ct = default)
	{
		var document = await FindAsync(StatusId, ct);
		return document is null ? RepositoryStatus.Initial : Deserialize<RepositoryStatus>(document);
	}

	public async Task<RepositoryStatus> UpdateStatusAsync(Func<RepositoryStatus, RepositoryStatus> update, CancellationToken ct = default)
	{
		while (true)
		{
			var document = await FindAsync(StatusId, ct);
			var current = document is null ? RepositoryStatus.Initial : Deserialize<RepositoryStatus>(document);
			var updated = update(current);
			var payload = JsonSerializer.Serialize(updated, Json);

			if (document is null)
			{
				try
				{
					await _state.InsertOneAsync(new BsonDocument { { "_id", StatusId }, { "version", 1L }, { "json", payload } }, cancellationToken: ct);
					return updated;
				}
				catch (MongoWriteException e) when (e.WriteError.Code == DuplicateKey)
				{
					continue; // another replica created it first
				}
			}

			var version = document["version"].AsInt64;
			var result = await _state.UpdateOneAsync(
				new BsonDocument { { "_id", StatusId }, { "version", version } },
				new BsonDocument("$set", new BsonDocument { { "version", version + 1 }, { "json", payload } }),
				cancellationToken: ct);
			if (result.MatchedCount == 1) return updated;
		}
	}

	public async Task<string?> GetSnapshotRevisionAsync(CancellationToken ct = default)
	{
		var document = await _state.Find(new BsonDocument("_id", SnapshotId))
			.Project(Builders<BsonDocument>.Projection.Include("revision"))
			.FirstOrDefaultAsync(ct);
		return document?["revision"].AsString;
	}

	public async Task<RepositorySnapshot?> GetSnapshotAsync(CancellationToken ct = default)
	{
		var document = await FindAsync(SnapshotId, ct);
		return document is null ? null : Deserialize<RepositorySnapshot>(document);
	}

	public Task SaveSnapshotAsync(RepositorySnapshot snapshot, CancellationToken ct = default)
	{
		return _state.ReplaceOneAsync(
			new BsonDocument("_id", SnapshotId),
			new BsonDocument
			{
				{ "_id", SnapshotId },
				{ "revision", snapshot.Revision },
				{ "json", JsonSerializer.Serialize(snapshot, Json) }
			},
			new ReplaceOptions { IsUpsert = true },
			ct);
	}

	private Task<BsonDocument?> FindAsync(string id, CancellationToken ct) =>
		_state.Find(new BsonDocument("_id", id)).FirstOrDefaultAsync(ct)!;

	private static T Deserialize<T>(BsonDocument document) =>
		JsonSerializer.Deserialize<T>(document["json"].AsString, Json)
		?? throw new InvalidOperationException($"Repository state '{document["_id"]}' is empty");
}
