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
			CREATE TABLE IF NOT EXISTS approvals(id INTEGER PRIMARY KEY, pin TEXT NOT NULL, revision TEXT NOT NULL,
				source TEXT NOT NULL, at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
			CREATE TABLE IF NOT EXISTS schedules(id INTEGER PRIMARY KEY, pin TEXT NOT NULL, profiles TEXT NOT NULL,
				source TEXT NOT NULL, at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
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

	/// <summary>Latest approval, unless the operator changed the configured pin since.</summary>
	public string ApprovedRevision(string pin)
	{
		lock (_gate)
		{
			using (var cmd = _db.CreateCommand())
			{
				cmd.CommandText = "SELECT pin, revision FROM approvals ORDER BY id DESC LIMIT 1";
				using var reader = cmd.ExecuteReader();
				if (reader.Read() && reader.GetString(0) == pin) return reader.GetString(1);
			}
			Approve(pin, pin, "config");
			return pin;
		}
	}

	/// <summary>Rows are only added, which keeps the history of approvals.</summary>
	public void Approve(string pin, string revision, string source) =>
		Execute("INSERT INTO approvals(pin,revision,source) VALUES(@p0,@p1,@p2)", pin, revision, source);

	/// <summary>Schedules in force, with the configured ones they started from.</summary>
	public (long Version, string Pin, string Profiles, string Source)? Schedules()
	{
		lock (_gate)
		{
			using var cmd = _db.CreateCommand();
			cmd.CommandText = "SELECT id, pin, profiles, source FROM schedules ORDER BY id DESC LIMIT 1";
			using var reader = cmd.ExecuteReader();
			return reader.Read() ? (reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)) : null;
		}
	}

	/// <summary>Rows are only added: the row id is the version, and it never goes back.</summary>
	public long SaveSchedules(string pin, string profiles, string source)
	{
		lock (_gate)
		{
			Execute("INSERT INTO schedules(pin,profiles,source) VALUES(@p0,@p1,@p2)", pin, profiles, source);
			return Schedules()!.Value.Version;
		}
	}

	public bool Begin(Guid id, Guid attempt) =>
		Execute("INSERT OR IGNORE INTO jobs(id,attempt) VALUES(@p0,@p1)", id, attempt) == 1;

	public void Append(Guid id, int seq, string text) =>
		Execute("INSERT INTO logs VALUES(@p0,@p1,@p2)", id, seq, text);

	public void InterruptOrphans() => Execute("UPDATE jobs SET exit=-3 WHERE exit IS NULL");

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
				ON jobs.id=logs.id AND logs.seq>=@seq WHERE done=0 ORDER BY logs.seq LIMIT 512
				""";
			cmd.Parameters.AddWithValue("@seq", sequence);
			using var reader = cmd.ExecuteReader();
			if (!reader.Read()) return null;
			var text = reader.IsDBNull(2) ? null : reader.GetString(2);
			var id = reader.GetGuid(0);
			var attempt = reader.GetGuid(1);
			if (text is null) return new(id, attempt, sequence, ExitCode: reader.IsDBNull(3) ? null : reader.GetInt32(3));
			var bytes = System.Text.Encoding.UTF8.GetByteCount(text);
			List<string>? rest = null;
			while (bytes < 65536 && reader.Read())
			{
				var line = reader.GetString(2);
				bytes += System.Text.Encoding.UTF8.GetByteCount(line);
				if (bytes > 65536) break;
				(rest ??= []).Add(line);
			}
			return new(id, attempt, sequence, text, Rest: rest);
		}
	}

	public void Dispose() => _db.Dispose();
}
