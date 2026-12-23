using System.ComponentModel.DataAnnotations;

namespace AnsibleUi.Abstractions.Models;

public sealed record RevisionCommit(string Hash, string Author, string Date, string Subject);

/// <param name="Status">Git status letter: A, M, D or T.</param>
public sealed record RevisionFile(string Status, string Path);

/// <param name="Files">Changed files inside the watched paths.</param>
/// <param name="OtherFiles">Number of changed files outside the watched paths. The diff omits them.</param>
public sealed record RevisionChanges(List<RevisionCommit> Commits, List<RevisionFile> Files, int OtherFiles, string Diff, bool Truncated);

/// <summary>What the operator approves. The Rebond serializes it once, its exact text is hashed into the challenge.</summary>
/// <param name="Base">Last approved revision.</param>
/// <param name="Changes">Null when the clone or the last approved revision is missing.</param>
public sealed record RevisionReview(string Purpose, string Audience, string Revision, string Base,
	RevisionChanges? Changes, DateTime Expires, string Nonce);

/// <summary>Upstream revision the Rebond refuses to use until the operator approves it.</summary>
/// <param name="Content">Serialized <see cref="RevisionReview" />.</param>
/// <param name="Challenge">Base64url SHA-256 of <paramref name="Content" />, so the browser detects altered content.</param>
/// <param name="CredentialIds">Passkeys enrolled on the Rebond.</param>
/// <param name="Error">Why the Rebond refused the previous proof.</param>
public sealed record PendingRevision(string Revision, string Content, string Challenge, DateTime Expires,
	string? RelyingPartyId, List<string> CredentialIds, string? Error = null);

/// <summary>WebAuthn assertion, base64url encoded. The API relays it, only the Rebond verifies it.</summary>
public sealed record RevisionProof(
	[MaxLength(100)] string Challenge,
	[MaxLength(2000)] string CredentialId,
	[MaxLength(8000)] string ClientData,
	[MaxLength(8000)] string AuthenticatorData,
	[MaxLength(8000)] string Signature);
