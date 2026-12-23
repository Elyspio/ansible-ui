using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using AnsibleUi.Abstractions.Models;

namespace AnsibleUi.Runner;

/// <summary>The upstream revision awaits the operator. Expected, so it is not a publication failure.</summary>
public sealed class UnapprovedRevisionException() : Exception("Unapproved upstream revision");

/// <summary>
///     Decides on the Rebond which upstream revision may be used. The pending request and its nonce live in
///     memory: a restart invalidates every proof already produced. Called from the single runner loop.
/// </summary>
/// <param name="pin">ApprovedRevision of the local configuration. Changing it overrides earlier approvals.</param>
/// <param name="compare">Compares two revisions, without moving the checkout.</param>
public sealed class RevisionGate(Journal journal, ApprovalOptions options, string pin, string audience,
	Func<string, string, CancellationToken, Task<RevisionChanges?>> compare, TimeProvider clock)
{
	private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
	private readonly PasskeyVerifier _passkeys = new(options);
	private PendingRevision? _pending;

	/// <returns>Null when <paramref name="head" /> is approved, otherwise the request to show the operator.</returns>
	public async Task<PendingRevision?> CheckAsync(string head, CancellationToken ct)
	{
		var approved = journal.ApprovedRevision(pin);
		if (head == approved) return _pending = null;
		if (_pending?.Revision != head || _pending.Base != approved)
		{
			var changes = await compare(approved, head, ct);
			if (options.WatchedPaths.Count > 0 && changes?.Files.Count == 0)
			{
				journal.Approve(pin, head, "unchanged");
				Console.Error.WriteLine($"Revision {head} approved: no watched path changed.");
				return _pending = null;
			}
			Console.Error.WriteLine($"Revision {head} awaits approval.");
			_pending = Renew(new(head, approved, changes, null, default, null, []));
		}
		// The API must always hold a request that leaves the operator time to sign.
		else if (_pending.Expires - clock.GetUtcNow().UtcDateTime < Lifetime / 2) _pending = Renew(_pending);
		return _pending;
	}

	/// <summary>Accepts a proof for the exact pending revision. Any proof, valid or not, consumes the challenge.</summary>
	public bool TryApprove(RevisionProof proof)
	{
		if (_pending is not { Challenge: { } challenge } pending) return false;
		try
		{
			if (proof.Challenge != challenge || pending.Expires <= clock.GetUtcNow().UtcDateTime)
				throw new InvalidDataException("Expired approval request");
			_passkeys.Verify(proof, challenge);
		}
		catch (InvalidDataException ex)
		{
			Console.Error.WriteLine($"Approval of {pending.Revision} refused: {ex.Message}.");
			_pending = Renew(pending) with { Error = ex.Message };
			return false;
		}
		journal.Approve(pin, pending.Revision, "passkey:" + proof.CredentialId);
		Console.Error.WriteLine($"Revision {pending.Revision} approved with passkey {proof.CredentialId}.");
		_pending = null;
		return true;
	}

	private PendingRevision Renew(PendingRevision pending)
	{
		var expires = (clock.GetUtcNow() + Lifetime).UtcDateTime;
		if (options.Credentials.Count == 0) return pending with { Expires = expires };
		// JSON keeps the encoding unambiguous. The nonce makes each request single-use.
		var binding = JsonSerializer.SerializeToUtf8Bytes(new[]
		{
			"ansible-ui/approve-revision/v1", audience, pending.Base, pending.Revision,
			expires.ToString("O"), Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
		});
		return pending with
		{
			Challenge = Base64Url.EncodeToString(SHA256.HashData(binding)), Expires = expires,
			RelyingPartyId = options.RelyingPartyId, CredentialIds = options.Credentials.Select(c => c.Id).ToList()
		};
	}
}
