using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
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
	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
	private RevisionReview? _review;
	private PendingRevision? _pending;

	/// <summary>Request replaced by a routine renewal. A proof already on its way stays valid until it expires.</summary>
	private PendingRevision? _previous;

	public bool IsPending => _review is not null;

	/// <returns>Null when <paramref name="head" /> is approved, otherwise the request to show the operator.</returns>
	public async Task<PendingRevision?> CheckAsync(string head, CancellationToken ct)
	{
		var approved = journal.ApprovedRevision(pin);
		if (head == approved) return Clear();
		if (_review?.Revision != head || _review.Base != approved)
		{
			var changes = await compare(approved, head, ct);
			if (options.WatchedPaths.Count > 0 && changes?.Files.Count == 0)
			{
				journal.Approve(pin, head, "unchanged");
				Console.Error.WriteLine($"Revision {head} approved: no watched path changed.");
				return Clear();
			}
			Console.Error.WriteLine($"Revision {head} awaits approval.");
			Clear();
			_review = new("ansible-ui/approve-revision/v1", audience, head, approved, changes, default, "");
			_pending = Request(_review);
		}
		// The API must always hold a request that leaves the operator time to sign.
		else if (_pending!.Expires - clock.GetUtcNow().UtcDateTime < Lifetime / 2)
		{
			_previous = _pending;
			_pending = Request(_review);
		}
		return _pending;
	}

	private PendingRevision? Clear()
	{
		_review = null;
		return _pending = _previous = null;
	}

	/// <summary>Accepts a proof for the exact pending revision. Any proof, valid or not, consumes the open requests.</summary>
	public bool TryApprove(RevisionProof proof)
	{
		if (_review is not { } review) return false;
		try
		{
			var now = clock.GetUtcNow().UtcDateTime;
			if (!new[] { _pending, _previous }.Any(p => p?.Challenge == proof.Challenge && p.Expires > now))
				throw new InvalidDataException("Expired approval request");
			_passkeys.Verify(proof, proof.Challenge);
		}
		catch (InvalidDataException ex)
		{
			Console.Error.WriteLine($"Approval of {review.Revision} refused: {ex.Message}.");
			_previous = null;
			_pending = Request(review) with { Error = ex.Message };
			return false;
		}
		journal.Approve(pin, review.Revision, "passkey:" + proof.CredentialId);
		Console.Error.WriteLine($"Revision {review.Revision} approved with passkey {proof.CredentialId}.");
		Clear();
		return true;
	}

	private PendingRevision Request(RevisionReview review)
	{
		var expires = (clock.GetUtcNow() + Lifetime).UtcDateTime;
		// The nonce makes each request single-use.
		var content = JsonSerializer.Serialize(
			review with { Expires = expires, Nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) }, Json);
		return new(review.Revision, content, Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(content))),
			expires, options.RelyingPartyId, options.Credentials.Select(c => c.Id).ToList());
	}
}
