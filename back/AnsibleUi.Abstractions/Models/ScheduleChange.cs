using System.ComponentModel.DataAnnotations;

namespace AnsibleUi.Abstractions.Models;

/// <summary>Schedules in force on the Rebond, which alone decides them. The API only displays this copy.</summary>
/// <param name="Version">Grows with every change. A change applies to one version only.</param>
/// <param name="Editing">Null when the Rebond has no enrolled passkey.</param>
/// <param name="Outcome">Answer to the last change received since the worker started.</param>
public sealed record ScheduleState(long Version, ScheduleProfile[] Profiles, ScheduleEditing? Editing = null, ScheduleOutcome? Outcome = null);

/// <summary>What the browser needs to sign a change that the Rebond can accept.</summary>
/// <param name="Limits">Allowed targets. The empty string is the whole inventory.</param>
public sealed record ScheduleEditing(string Audience, string[] Playbooks, string[] Limits,
	string RelyingPartyId, List<string> CredentialIds);

/// <param name="Challenge">Challenge of the change this answers.</param>
/// <param name="Error">Null when the change was applied.</param>
public sealed record ScheduleOutcome(string Challenge, string? Error);

public enum ScheduleAction { Create, Update, Delete }

/// <summary>What the operator signs. The browser serializes it once, its exact text is hashed into the challenge.</summary>
/// <param name="Version">Version the operator saw. Applying the change moves it, so a proof works once.</param>
/// <param name="Profile">Null for a deletion.</param>
public sealed record ScheduleChange(string Purpose, string Audience, long Version, DateTimeOffset Expires, string Nonce,
	ScheduleAction Action, string Id, ScheduleProfile? Profile)
{
	public const string ExpectedPurpose = "ansible-ui/change-schedule/v1";
	public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
}

/// <param name="Content">Serialized <see cref="ScheduleChange" />.</param>
public sealed record SignedScheduleChange([MaxLength(4000)] string Content, RevisionProof Proof);
