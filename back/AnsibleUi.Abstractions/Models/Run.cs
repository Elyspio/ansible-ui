using System.Text.Json.Serialization;

namespace AnsibleUi.Abstractions.Models;

/// <summary>A single execution of a playbook, from submission to terminal state.</summary>
public sealed class Run
{
	[JsonIgnore] public SignedJob? Authorization { get; set; }
	[JsonIgnore] public bool Active { get; set; }
	[JsonIgnore] public Guid? Attempt { get; set; }
	public string? ScheduleId { get; init; }
	public int NextSequence { get; set; }
	public DateTime? LastContact { get; set; }
	public string? Revision { get; set; }

	public Guid Id { get; init; } = Guid.CreateVersion7();

	/// <summary>Playbook path relative to the Ansible directory (e.g. "playbooks/network/deploy_haproxy.yaml").</summary>
	public required string Playbook { get; init; }

	public required RunOptions Options { get; init; }

	public RunStatus Status { get; set; } = RunStatus.Queued;

	/// <summary>Brouillon the Run executes; null for a Run of the Révision distante.</summary>
	public DraftRunSource? Draft { get; init; }

	/// <summary>User (claim "name") who submitted the run.</summary>
	public required string RequestedBy { get; init; }

	public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
	public DateTime? StartedAt { get; set; }
	public DateTime? FinishedAt { get; set; }

	/// <summary>ansible-playbook exit code; null until finished (or unknown for Interrupted).</summary>
	public int? ExitCode { get; set; }

	/// <summary>Full raw output (ANSI), stored as appended chunks.</summary>
	public List<string> Output { get; set; } = [];

	/// <summary>Per-host summary parsed from the final PLAY RECAP; empty until finished.</summary>
	public List<HostRecap> Recap { get; set; } = [];

	/// <summary>
	///     Cancel request for a Running Run, persisted so it reaches the replica executing it. Internal
	///     coordination only: never serialized to clients.
	/// </summary>
	[JsonIgnore]
	public bool CancelRequested { get; set; }
}

/// <summary>Launch options — the only knobs exposed in v1.</summary>
public sealed record RunOptions
{
	/// <summary>--limit target (host/group patterns); null or empty = whole inventory.</summary>
	public string? Limit { get; init; }

	public bool Check { get; init; }
	public bool Diff { get; init; }
}

public enum RunStatus
{
	Queued,
	Running,
	Succeeded,
	Failed,
	Canceled,
	Interrupted
}

/// <summary>One host line of the PLAY RECAP.</summary>
public sealed record HostRecap(string Host, int Ok, int Changed, int Unreachable, int Failed, int Skipped);

/// <summary>Run de brouillon: the pushed Brouillon commit it executes, frozen at submission.</summary>
public sealed record DraftRunSource(Guid DraftId, string Title, string Branch, string Revision, string? PullRequestUrl);
