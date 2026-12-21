using AnsibleUi.Abstractions.Models;
using Microsoft.Data.Sqlite;

namespace AnsibleUi.Runner;

/// <summary>One writer per Rebond. Committed IDs survive acknowledgment and MongoDB restores.</summary>
public sealed class Journal : IDisposable
{
	private readonly SqliteConnection _db;
	private readonly object _gate = new();

	public Journal(string path)
	{
		_db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
		_db.Open();
		Execute("""
			PRAGMA journal_mode=WAL;
			PRAGMA synchronous=FULL;
			CREATE TABLE IF NOT EXISTS jobs(id TEXT PRIMARY KEY, attempt TEXT NOT NULL, exit INTEGER, done INTEGER DEFAULT 0);
			CREATE TABLE IF NOT EXISTS logs(id TEXT, seq INTEGER, chunk TEXT, PRIMARY KEY(id,seq));
			UPDATE jobs SET exit=-3 WHERE exit IS NULL;
			""");
	}

	private int Execute(string sql, params object[] values)
	{
		lock (_gate)
		{
			using var cmd = _db.CreateCommand();
			cmd.CommandText = sql;
			for (var i = 0; i < values.Length; i++) cmd.Parameters.AddWithValue($"@p{i}", values[i]);
			return cmd.ExecuteNonQuery();
		}
	}

	public bool Begin(Guid id, Guid attempt) =>
		Execute("INSERT OR IGNORE INTO jobs(id,attempt) VALUES(@p0,@p1)", id, attempt) == 1;

	public void Append(Guid id, int seq, string text) =>
		Execute("INSERT INTO logs VALUES(@p0,@p1,@p2)", id, seq, text);

	public void Finish(Guid id, int exit) => Execute("UPDATE jobs SET exit=@p1 WHERE id=@p0", id, exit);

	public void Acknowledge(Guid id) =>
		Execute("UPDATE jobs SET done=1 WHERE id=@p0; DELETE FROM logs WHERE id=@p0", id);

	public Progress? Next(int sequence)
	{
		lock (_gate)
		{
			using var cmd = _db.CreateCommand();
			cmd.CommandText = """
				SELECT jobs.id, attempt, chunk, exit FROM jobs LEFT JOIN logs
				ON jobs.id=logs.id AND logs.seq=@seq WHERE done=0 LIMIT 1
				""";
			cmd.Parameters.AddWithValue("@seq", sequence);
			using var reader = cmd.ExecuteReader();
			if (!reader.Read()) return null;
			var text = reader.IsDBNull(2) ? null : reader.GetString(2);
			return new(reader.GetGuid(0), reader.GetGuid(1), sequence, text,
				text is null && !reader.IsDBNull(3) ? reader.GetInt32(3) : null);
		}
	}

	public void Dispose() => _db.Dispose();
}
