namespace AnsibleUi.Runner;

/// <summary>Optional local trust for revisions newer than ApprovedRevision. Never supplied by the API.</summary>
public sealed class ApprovalOptions
{
	public const string SectionName = "Approval";

	public string RelyingPartyId { get; set; } = "";
	public string Origin { get; set; } = "";
	public List<PasskeyOptions> Credentials { get; set; } = [];

	/// <summary>
	///     Repository paths the Runs depend on. A revision that changes none of them is approved automatically.
	///     Empty: every revision needs the operator.
	/// </summary>
	public List<string> WatchedPaths { get; set; } = [];

	public ApprovalOptions Validate()
	{
		if (WatchedPaths.Any(p => string.IsNullOrWhiteSpace(p) || p.Contains('\\') ||
		                          p.Split('/').Any(s => s is "" or "." or "..")))
			throw new InvalidDataException("Approval:WatchedPaths takes paths relative to the repository root");
		if (Credentials.Count == 0) return this;
		if (!Uri.TryCreate(Origin, UriKind.Absolute, out var origin) || origin.GetLeftPart(UriPartial.Authority) != Origin ||
		    (origin.Scheme != "https" && !(origin.IsLoopback && origin.Scheme == "http")))
			throw new InvalidDataException("Approval:Origin must be the exact HTTPS origin of the frontend");
		if (RelyingPartyId.Length == 0 ||
		    (origin.Host != RelyingPartyId && !origin.Host.EndsWith("." + RelyingPartyId, StringComparison.Ordinal)))
			throw new InvalidDataException("Approval:RelyingPartyId must match the origin");
		return this;
	}
}

public sealed class PasskeyOptions
{
	/// <summary>Base64url credential ID.</summary>
	public string Id { get; set; } = "";

	/// <summary>Base64 SubjectPublicKeyInfo, ECDSA P-256 or RSA.</summary>
	public string PublicKey { get; set; } = "";
}
