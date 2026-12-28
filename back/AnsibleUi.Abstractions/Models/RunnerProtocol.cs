using System.Security.Cryptography;
using System.Text.Json;

namespace AnsibleUi.Abstractions.Models;

public sealed record Manifest(Guid RunId, string Audience, string Issuer, string Subject,
	string Revision, string Playbook, RunOptions Options, DateTimeOffset Expires, string? ScheduleId = null);

/// <summary>Sign the exact bytes sent to the runner. The RunId is also the single-use nonce.</summary>
public sealed record SignedJob(byte[] Payload, byte[] Signature)
{
	public static SignedJob Sign(Manifest manifest, ECDsa key)
	{
		var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
		return new(bytes, key.SignData(bytes, HashAlgorithmName.SHA256));
	}

	public Manifest Verify(ECDsa key, Guid id, string audience, string issuer, string subject, DateTimeOffset now, bool allowSchedules = false)
	{
		if (!key.VerifyData(Payload, Signature, HashAlgorithmName.SHA256))
			throw new InvalidDataException("Invalid job signature");
		var m = JsonSerializer.Deserialize<Manifest>(Payload) ?? throw new InvalidDataException();
		if (m.RunId != id || m.Audience != audience || m.Issuer != issuer || m.Subject != (m.ScheduleId is null ? subject : ScheduleProfile.ServiceSubject) ||
		    (m.ScheduleId != null && !allowSchedules) ||
		    m.Expires <= now || m.Expires > now.AddHours(1))
			throw new InvalidDataException("Invalid job binding or lifetime");
		return m;
	}
}

public sealed record Assignment(Guid Id, Guid Attempt, SignedJob Job);
public sealed record Progress(Guid Id, Guid Attempt, int Sequence, string? Output = null, int? ExitCode = null, bool Start = false, bool Abort = false, List<string>? Rest = null);
public sealed record Receipt(bool Cancel, bool Finished, int Next, bool Started = false);
public sealed record Publication(RepositorySnapshot Snapshot, List<RepositoryFile> Files);
