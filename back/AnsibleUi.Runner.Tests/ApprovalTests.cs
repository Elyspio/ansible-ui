using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AnsibleUi.Abstractions.Models;
using AnsibleUi.Runner;
using Shouldly;
using Xunit;

namespace AnsibleUi.Runner.Tests;

public sealed class ApprovalTests
{
	private const string Pin = "pinned";
	private const string Origin = "https://ansible.example.org";
	private const string RelyingParty = "ansible.example.org";
	internal const string Credential = "Y3JlZGVudGlhbA"; // test value, gitleaks:allow

	private sealed class Clock : TimeProvider
	{
		public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
		public override DateTimeOffset GetUtcNow() => Now;
	}

	/// <summary>Software authenticator. Each argument breaks one property of the assertion.</summary>
	internal static RevisionProof Sign(AsymmetricAlgorithm key, string challenge, string origin = Origin, string relyingParty = RelyingParty,
		byte flags = 0x1D, string type = "webauthn.get", bool crossOrigin = false, string credential = Credential)
	{
		var client = JsonSerializer.SerializeToUtf8Bytes(new { type, challenge, origin, crossOrigin });
		byte[] authenticator = [.. SHA256.HashData(Encoding.UTF8.GetBytes(relyingParty)), flags, 0, 0, 0, 0];
		byte[] signed = [.. authenticator, .. SHA256.HashData(client)];
		var signature = key is ECDsa ec
			? ec.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)
			: ((RSA)key).SignData(signed, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
		return new(challenge, credential, Base64Url.EncodeToString(client), Base64Url.EncodeToString(authenticator), Base64Url.EncodeToString(signature));
	}

	internal static ApprovalOptions Options(AsymmetricAlgorithm key, params string[] watched) => new ApprovalOptions
	{
		RelyingPartyId = RelyingParty, Origin = Origin, WatchedPaths = [.. watched],
		Credentials = [new() { Id = Credential, PublicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()) }]
	}.Validate();

	private static RevisionChanges Changes(params string[] watched) =>
		new([], watched.Select(p => new RevisionFile("M", p)).ToList(), 1, "", false);

	private static RevisionGate Gate(Journal journal, ApprovalOptions options, RevisionChanges? changes, TimeProvider? clock = null, string pin = Pin) =>
		new(journal, options, pin, "lab", (_, _, _) => Task.FromResult(changes), clock ?? TimeProvider.System);

	private static string? Base(PendingRevision pending) => JsonDocument.Parse(pending.Content).RootElement.GetProperty("base").GetString();

	private static CancellationToken Ct => TestContext.Current.CancellationToken;

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task Passkey_approves_only_the_pending_revision_and_survives_a_restart(bool useRsa)
	{
		using AsymmetricAlgorithm key = useRsa ? RSA.Create(2048) : ECDsa.Create(ECCurve.NamedCurves.nistP256);
		using var journal = new Journal(":memory:");
		var gate = Gate(journal, Options(key, "ansible"), Changes("ansible/site.yml"));
		(await gate.CheckAsync(Pin, Ct)).ShouldBeNull();
		var pending = (await gate.CheckAsync("next", Ct))!;
		(Base(pending), pending.RelyingPartyId, pending.CredentialIds.Single()).ShouldBe((Pin, RelyingParty, Credential));
		pending.Challenge.ShouldBe(Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(pending.Content))));
		(await gate.CheckAsync("next", Ct))!.Challenge.ShouldBe(pending.Challenge);

		gate.TryApprove(Sign(key, pending.Challenge)).ShouldBeTrue();
		(await gate.CheckAsync("next", Ct)).ShouldBeNull();
		var restarted = Gate(journal, Options(key, "ansible"), Changes("ansible/site.yml"));
		(await restarted.CheckAsync("next", Ct)).ShouldBeNull();
		Base((await restarted.CheckAsync("later", Ct))!).ShouldBe("next");
	}

	public static TheoryData<string> Forgeries => ["origin", "party", "presence", "verification", "backup", "type", "cross", "credential", "key", "signature", "client", "junk"];

	[Theory]
	[MemberData(nameof(Forgeries))]
	public async Task Forged_proofs_are_refused_and_consume_the_challenge(string forgery)
	{
		using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
		using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
		using var journal = new Journal(":memory:");
		var gate = Gate(journal, Options(key), Changes("site.yml"));
		var challenge = (await gate.CheckAsync("next", Ct))!.Challenge;
		var valid = Sign(key, challenge);
		var proof = forgery switch
		{
			"origin" => Sign(key, challenge, origin: "https://ansible.example.org.evil.test"),
			"party" => Sign(key, challenge, relyingParty: "evil.test"),
			"presence" => Sign(key, challenge, flags: 0x04),
			"verification" => Sign(key, challenge, flags: 0x01),
			"backup" => Sign(key, challenge, flags: 0x15),
			"type" => Sign(key, challenge, type: "webauthn.create"),
			"cross" => Sign(key, challenge, crossOrigin: true),
			"credential" => Sign(key, challenge, credential: "b3RoZXI"),
			"key" => Sign(other, challenge),
			"signature" => valid with { Signature = Sign(key, "unrelated").Signature },
			// Signed for another challenge, then relabelled with the current one.
			"client" => Sign(key, "unrelated") with { Challenge = challenge },
			_ => valid with { ClientData = "!" }
		};

		gate.TryApprove(proof).ShouldBeFalse();
		var renewed = (await gate.CheckAsync("next", Ct))!;
		renewed.Error.ShouldNotBeNull();
		renewed.Challenge.ShouldNotBe(challenge);
		gate.TryApprove(valid).ShouldBeFalse();
	}

	[Fact]
	public async Task Proof_expires_and_never_covers_a_later_revision_or_another_process()
	{
		using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
		using var journal = new Journal(":memory:");
		var clock = new Clock();
		var gate = Gate(journal, Options(key), Changes("site.yml"), clock);
		var first = Sign(key, (await gate.CheckAsync("next", Ct))!.Challenge);
		(await gate.CheckAsync("later", Ct))!.Revision.ShouldBe("later");
		gate.TryApprove(first).ShouldBeFalse();

		var second = (await gate.CheckAsync("later", Ct))!;
		clock.Now = second.Expires;
		gate.TryApprove(Sign(key, second.Challenge)).ShouldBeFalse();

		var third = Sign(key, (await gate.CheckAsync("later", Ct))!.Challenge);
		var restarted = Gate(journal, Options(key), Changes("site.yml"), clock);
		restarted.TryApprove(third).ShouldBeFalse();
		await restarted.CheckAsync("later", Ct);
		restarted.TryApprove(third).ShouldBeFalse();
	}

	[Fact]
	public async Task Request_is_renewed_before_the_operator_runs_out_of_time()
	{
		using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
		using var journal = new Journal(":memory:");
		var clock = new Clock();
		var gate = Gate(journal, Options(key), Changes("site.yml"), clock);
		var first = (await gate.CheckAsync("next", Ct))!;
		clock.Now = clock.Now.AddMinutes(4);
		(await gate.CheckAsync("next", Ct))!.Challenge.ShouldBe(first.Challenge);
		clock.Now = clock.Now.AddMinutes(2);
		(await gate.CheckAsync("next", Ct))!.Challenge.ShouldNotBe(first.Challenge);
		// Signed just before the renewal, received just after.
		gate.TryApprove(Sign(key, first.Challenge)).ShouldBeTrue();
	}

	[Fact]
	public async Task Only_a_comparison_without_watched_changes_is_approved_automatically()
	{
		using var journal = new Journal(":memory:");
		var watched = new ApprovalOptions { WatchedPaths = ["ansible"] }.Validate();
		(await Gate(journal, watched, null).CheckAsync("rewritten", Ct)).ShouldNotBeNull();
		(await Gate(journal, watched, Changes("ansible/site.yml")).CheckAsync("a", Ct))!.CredentialIds.ShouldBeEmpty();
		(await Gate(journal, new(), Changes()).CheckAsync("a", Ct)).ShouldNotBeNull();
		(await Gate(journal, watched, Changes()).CheckAsync("a", Ct)).ShouldBeNull();
		journal.ApprovedRevision(Pin).ShouldBe("a");
	}

	[Fact]
	public void Changing_the_configured_pin_overrides_earlier_approvals()
	{
		using var journal = new Journal(":memory:");
		journal.ApprovedRevision("a").ShouldBe("a");
		journal.Approve("a", "b", "passkey:x");
		journal.ApprovedRevision("a").ShouldBe("b");
		journal.ApprovedRevision("c").ShouldBe("c");
		journal.ApprovedRevision("a").ShouldBe("a");
	}

	[Fact]
	public void Unsafe_configuration_is_refused()
	{
		using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
		using var weak = RSA.Create(1024);
		using var curve = ECDsa.Create(ECCurve.NamedCurves.nistP384);
		foreach (var path in new[] { "", "/ansible", "ansible/", "../ansible", "." })
			Should.Throw<InvalidDataException>(() => new ApprovalOptions { WatchedPaths = [path] }.Validate());
		foreach (var origin in new[] { "http://ansible.example.org", Origin + "/", "https://evilansible.example.org", "" })
		{
			var options = Options(key);
			options.Origin = origin;
			Should.Throw<InvalidDataException>(() => options.Validate());
		}
		Should.Throw<InvalidDataException>(() => new PasskeyVerifier(Options(weak)));
		Should.Throw<InvalidDataException>(() => new PasskeyVerifier(Options(curve)));
	}

	[Fact]
	public async Task Waiting_for_approval_is_not_a_publication_failure()
	{
		var clock = new Clock();
		var schedule = new PublicationSchedule(clock);
		var checks = 0;
		Task Tick() => schedule.TryPublishAsync(() =>
		{
			checks++;
			throw new UnapprovedRevisionException();
		}, _ => throw new InvalidOperationException(), _ => Task.CompletedTask, Ct);

		await Tick();
		clock.Now = clock.Now.AddSeconds(119);
		await Tick();
		checks.ShouldBe(1);
		clock.Now = clock.Now.AddSeconds(1);
		await Tick();
		checks.ShouldBe(2);
		schedule.RequestRefresh().ShouldBeTrue();
		await Tick();
		checks.ShouldBe(3);
	}

	[Fact]
	public async Task An_approval_decision_skips_the_retry_delay()
	{
		var schedule = new PublicationSchedule(new Clock());
		var checks = 0;
		Task Tick() => schedule.TryPublishAsync(() =>
		{
			checks++;
			throw new HttpRequestException();
		}, _ => throw new InvalidOperationException(), _ => Task.CompletedTask, Ct);

		await Tick();
		schedule.RequestRefresh().ShouldBeFalse();
		schedule.RequestRefresh(force: true).ShouldBeTrue();
		await Tick();
		checks.ShouldBe(2);
	}
}
