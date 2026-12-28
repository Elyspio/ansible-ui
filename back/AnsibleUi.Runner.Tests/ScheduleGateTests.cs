using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AnsibleUi.Abstractions.Models;
using Shouldly;
using Xunit;

namespace AnsibleUi.Runner.Tests;

public sealed class ScheduleGateTests : IDisposable
{
	private const string Audience = "lab";
	private static readonly SchedulePolicy Policy = new(["audit.yml", "backup.yml"], ["web", ""]);

	private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
	private readonly Journal _journal = new(":memory:");

	private readonly ScheduleProfile _profile = new()
	{
		Id = "audit", Playbook = "audit.yml", Limit = "web", EveryHours = 2, OffsetMinutes = 5
	};

	private ScheduleGate Gate(params ScheduleProfile[] configured) =>
		new(_journal, ApprovalTests.Options(_key), configured, Policy, Audience, TimeProvider.System);

	/// <summary>Same document as the browser. <paramref name="alter" /> breaks one property before the signature.</summary>
	private SignedScheduleChange Change(ScheduleGate gate, string action, ScheduleProfile profile, Action<JsonObject>? alter = null)
	{
		var content = new JsonObject
		{
			["purpose"] = "ansible-ui/change-schedule/v1", ["audience"] = Audience, ["version"] = gate.State.Version,
			["expires"] = DateTimeOffset.UtcNow.AddMinutes(10).ToString("O"), ["nonce"] = "nonce", ["action"] = action, ["id"] = profile.Id,
			["profile"] = action == "delete" ? null : JsonSerializer.SerializeToNode(profile, JsonSerializerOptions.Web)
		};
		alter?.Invoke(content);
		return Sign(content.ToJsonString());
	}

	private SignedScheduleChange Sign(string content) =>
		new(content, ApprovalTests.Sign(_key, Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(content)))));

	[Fact]
	public void Passkey_creates_edits_and_deletes_schedules_that_survive_a_restart()
	{
		var gate = Gate();
		var version = gate.State.Version;
		var create = Change(gate, "create", _profile);
		gate.TryApply(create).ShouldBeTrue();
		gate.State.Outcome.ShouldBe(new(create.Proof.Challenge, null));
		gate.State.Version.ShouldBeGreaterThan(version);

		var edited = _profile with { Limit = null, Playbook = "backup.yml" };
		gate.TryApply(Change(gate, "update", edited)).ShouldBeTrue();
		var restarted = Gate();
		restarted.Profiles.ShouldBe([edited]);
		restarted.State.Version.ShouldBe(gate.State.Version);

		restarted.TryApply(Change(restarted, "delete", edited)).ShouldBeTrue();
		Gate().Profiles.ShouldBeEmpty();
	}

	[Fact]
	public void A_proof_works_once_and_only_for_the_version_the_operator_saw()
	{
		var gate = Gate();
		var create = Change(gate, "create", _profile);
		var concurrent = Change(gate, "create", _profile with { Id = "other" });
		gate.TryApply(create).ShouldBeTrue();
		gate.TryApply(concurrent).ShouldBeFalse();
		gate.TryApply(Change(gate, "delete", _profile)).ShouldBeTrue();
		gate.TryApply(create).ShouldBeFalse();
		gate.Profiles.ShouldBeEmpty();
	}

	public static TheoryData<string> Refusals =>
	[
		"purpose", "audience", "version", "expired", "far", "extra", "duplicate", "number", "renamed", "missing", "playbook", "limit",
		"interval", "exists", "content", "key", "proof"
	];

	[Theory]
	[MemberData(nameof(Refusals))]
	public void Changes_outside_the_local_policy_or_not_signed_as_such_are_refused(string refusal)
	{
		using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
		var gate = Gate(_profile);
		var next = _profile with { Id = "next" };
		var valid = Change(gate, "create", next);
		var change = refusal switch
		{
			"purpose" => Change(gate, "create", next, c => c["purpose"] = "ansible-ui/approve-revision/v1"),
			"audience" => Change(gate, "create", next, c => c["audience"] = "other"),
			"version" => Change(gate, "create", next, c => c["version"] = gate.State.Version + 1),
			"expired" => Change(gate, "create", next, c => c["expires"] = DateTimeOffset.UtcNow.AddSeconds(-1).ToString("O")),
			"far" => Change(gate, "create", next, c => c["expires"] = DateTimeOffset.UtcNow.AddHours(1).ToString("O")),
			// A document that could also be displayed as a revision to approve.
			"extra" => Change(gate, "create", next, c => c["revision"] = "b"),
			"duplicate" => Sign(valid.Content.Replace("\"nonce\":", "\"id\":\"audit\",\"nonce\":")),
			"number" => Change(gate, "create", next, c => c["action"] = 0),
			"renamed" => Change(gate, "update", _profile, c => c["profile"]!["id"] = "next"),
			"missing" => Change(gate, "delete", next),
			"playbook" => Change(gate, "create", next with { Playbook = "site.yml" }),
			"limit" => Change(gate, "create", next with { Limit = "all" }),
			"interval" => Change(gate, "create", next with { EveryHours = 0 }),
			"exists" => Change(gate, "create", _profile),
			"content" => valid with { Content = valid.Content.Replace("web", "") },
			"key" => valid with { Proof = ApprovalTests.Sign(other, valid.Proof.Challenge) },
			_ => valid with { Proof = valid.Proof with { ClientData = "!" } }
		};
		var version = gate.State.Version;

		gate.TryApply(change).ShouldBeFalse();
		gate.State.Outcome!.Error.ShouldNotBeNull();
		gate.State.Outcome.Challenge.ShouldBe(change.Proof.Challenge);
		gate.Profiles.ShouldBe([_profile]);
		gate.State.Version.ShouldBe(version);
		gate.TryApply(valid).ShouldBeTrue();
	}

	[Fact]
	public void Changing_the_configuration_or_removing_the_passkeys_overrides_earlier_changes()
	{
		var gate = Gate(_profile);
		gate.TryApply(Change(gate, "delete", _profile)).ShouldBeTrue();
		Gate(_profile).Profiles.ShouldBeEmpty();

		var configured = _profile with { EveryHours = 4 };
		Gate(configured).Profiles.ShouldBe([configured]);
		var again = Gate(configured);
		again.TryApply(Change(again, "delete", configured)).ShouldBeTrue();

		var closed = new ScheduleGate(_journal, null, [configured], Policy, Audience, TimeProvider.System);
		closed.Profiles.ShouldBe([configured]);
		closed.State.Editing.ShouldBeNull();
		closed.TryApply(Change(closed, "delete", configured)).ShouldBeFalse();
		Gate(configured).Profiles.ShouldBe([configured]);
	}

	[Fact]
	public void Unsafe_configured_schedules_are_refused()
	{
		Should.Throw<InvalidDataException>(() => Gate(_profile, _profile));
		Should.Throw<InvalidDataException>(() => Gate(_profile with { Playbook = "site.yml" }));
	}

	public void Dispose()
	{
		_key.Dispose();
		_journal.Dispose();
	}
}
