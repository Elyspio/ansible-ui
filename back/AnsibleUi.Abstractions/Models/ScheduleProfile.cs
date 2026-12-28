using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AnsibleUi.Abstractions.Models;

public sealed record ScheduleProfile
{
	public const string ServiceSubject = "ansible-ui:scheduler";
	public required string Id { get; init; }
	public required string Playbook { get; init; }
	public string? Limit { get; init; }
	public int EveryHours { get; init; } = 1;
	public int OffsetMinutes { get; init; }
	public int TimeoutMinutes { get; init; } = 20;

	public void Validate()
	{
		if (Id is null || !Regex.IsMatch(Id, @"^[a-z0-9][a-z0-9_-]{0,63}\z") ||
		    string.IsNullOrWhiteSpace(Playbook) ||
		    EveryHours is < 1 or > 744 || OffsetMinutes < 0 || OffsetMinutes >= EveryHours * 60 ||
		    TimeoutMinutes is < 1 or > 1440)
			throw new InvalidDataException("Invalid schedule profile");
	}

	public DateTimeOffset Slot(DateTimeOffset now)
	{
		var origin = DateTimeOffset.UnixEpoch.AddMinutes(OffsetMinutes);
		var period = TimeSpan.FromHours(EveryHours).Ticks;
		var elapsed = (now - origin).Ticks;
		return origin.AddTicks(elapsed - ((elapsed % period + period) % period));
	}

	// Stable across retries and replicas. Include all local permissions in the nonce.
	public Guid RunId(string audience, DateTimeOffset slot) =>
		new(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { audience, profile = this, time = slot.ToUnixTimeSeconds() })).AsSpan(0, 16));

	/// <summary>The revision is not part of a schedule: the worker checks every manifest against the approved one.</summary>
	public void Check(Manifest job, DateTimeOffset now)
	{
		var slot = Slot(now);
		if (job.Subject != ServiceSubject || job.ScheduleId != Id ||
		    job.Playbook != Playbook || job.Options != new RunOptions { Limit = Limit } ||
		    now >= slot.AddMinutes(30) || RunId(job.Audience, slot) != job.RunId)
			throw new InvalidDataException("Outside local schedule policy");
	}
}

public sealed record ScheduleRequest(ScheduleProfile Profile, Guid RunId);
