using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AnsibleUi.Abstractions.Models;

namespace AnsibleUi.Runner;

/// <summary>Local limits of every schedule, whoever defines it.</summary>
public sealed record SchedulePolicy(string[] Playbooks, string[] Limits)
{
	public void Check(ScheduleProfile profile)
	{
		profile.Validate();
		if (!Playbooks.Contains(profile.Playbook) || !Limits.Contains(profile.Limit ?? ""))
			throw new InvalidDataException("Playbook or target outside the local allowlists");
	}
}

/// <summary>
///     Decides on the Rebond which schedules exist. A change needs a passkey enrolled in the local configuration.
///     Called from the single runner loop, so a schedule never changes during a Run.
/// </summary>
public sealed class ScheduleGate
{
	private const int MaxProfiles = 100;
	private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);
	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
	{
		// Content signed for another purpose must never be read as a schedule change.
		UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
		AllowDuplicateProperties = false,
		Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
	};

	private readonly Journal _journal;
	private readonly ApprovalOptions? _options;
	private readonly PasskeyVerifier? _passkeys;
	private readonly string _pin;
	private readonly SchedulePolicy _policy;
	private readonly string _audience;
	private readonly TimeProvider _clock;
	private long _version;
	private ScheduleOutcome? _outcome;

	/// <param name="configured">Schedules of the local configuration. Changing them overrides the changes made in the UI.</param>
	/// <param name="options">Null: no passkey, the configuration alone decides.</param>
	public ScheduleGate(Journal journal, ApprovalOptions? options, ScheduleProfile[] configured, SchedulePolicy policy,
		string audience, TimeProvider clock)
	{
		if (configured.Select(p => p.Id).Distinct().Count() != configured.Length)
			throw new InvalidDataException("Duplicate schedule id");
		foreach (var profile in configured) policy.Check(profile);
		(_journal, _options, _policy, _audience, _clock) = (journal, options, policy, audience, clock);
		_passkeys = options is { Credentials.Count: > 0 } ? new(options) : null;
		_pin = JsonSerializer.Serialize(configured, Json);

		// Without the Approval section, earlier changes are cancelled for good, like approved revisions.
		if (journal.Schedules() is { } saved && Read(saved.Pin).SequenceEqual(configured) &&
		    (options is not null || saved.Source == "config"))
			(_version, Profiles) = (saved.Version, Read(saved.Profiles));
		else
			(_version, Profiles) = (journal.SaveSchedules(_pin, _pin, "config"), configured);
	}

	public ScheduleProfile[] Profiles { get; private set; }

	public ScheduleState State => new(_version, Profiles,
		_passkeys is null ? null : new(_audience, _policy.Playbooks, _policy.Limits, _options!.RelyingPartyId,
			_options.Credentials.Select(c => c.Id).ToList()), _outcome);

	private static ScheduleProfile[] Read(string content) => JsonSerializer.Deserialize<ScheduleProfile[]>(content, Json)!;

	/// <summary>Applies a change signed for the current version. A refusal changes nothing.</summary>
	public bool TryApply(SignedScheduleChange request)
	{
		var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Content)));
		try
		{
			if (_passkeys is null) throw new InvalidDataException("No passkey enrolled");
			_passkeys.Verify(request.Proof, challenge);
			var change = JsonSerializer.Deserialize<ScheduleChange>(request.Content, Json) ?? throw new InvalidDataException("Empty change");
			var next = Apply(change);
			_version = _journal.SaveSchedules(_pin, JsonSerializer.Serialize(next, Json), "passkey:" + request.Proof.CredentialId);
			Profiles = next;
			_outcome = new(challenge, null);
			Console.Error.WriteLine($"Schedule {change.Id}: {change.Action} signed with passkey {request.Proof.CredentialId}.");
			return true;
		}
		catch (Exception ex) when (ex is InvalidDataException or JsonException)
		{
			var reason = ex is JsonException ? "Malformed change" : ex.Message;
			// The browser waits for the challenge it sent, even when the content was altered on the way.
			_outcome = new(request.Proof.Challenge, reason);
			Console.Error.WriteLine($"Schedule change refused: {reason}.");
			return false;
		}
	}

	private ScheduleProfile[] Apply(ScheduleChange change)
	{
		var now = _clock.GetUtcNow();
		if (change.Purpose != ScheduleChange.ExpectedPurpose || change.Audience != _audience)
			throw new InvalidDataException("Signed for another purpose");
		if (change.Expires <= now || change.Expires > now + ScheduleChange.Lifetime + ClockSkew)
			throw new InvalidDataException("Expired change, or wrong browser clock");
		if (change.Version != _version) throw new InvalidDataException("Schedules changed since");

		var index = Array.FindIndex(Profiles, p => p.Id == change.Id);
		if (change.Action == ScheduleAction.Create ? index >= 0 : index < 0)
			throw new InvalidDataException(index >= 0 ? "This name already exists" : "Unknown schedule");
		if (change.Action == ScheduleAction.Delete)
			return change.Profile is null ? [.. Profiles.Where(p => p.Id != change.Id)] : throw new InvalidDataException("Unexpected profile");

		if (change.Profile is not { } profile || profile.Id != change.Id) throw new InvalidDataException("Profile and name differ");
		_policy.Check(profile);
		if (index >= 0) return [.. Profiles.Select(p => p.Id == profile.Id ? profile : p)];
		return Profiles.Length < MaxProfiles ? [.. Profiles, profile] : throw new InvalidDataException("Too many schedules");
	}
}
