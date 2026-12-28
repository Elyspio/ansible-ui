export type RunStatus = "Queued" | "Running" | "Succeeded" | "Failed" | "Canceled" | "Interrupted";

export interface RunOptions {
	limit: string | null;
	check: boolean;
	diff: boolean;
}

export interface HostRecap {
	host: string;
	ok: number;
	changed: number;
	unreachable: number;
	failed: number;
	skipped: number;
}

export interface Run {
	scheduleId?: string | null;
	id: string;
	playbook: string;
	options: RunOptions;
	/** Set for a Run de brouillon. */
	draft: DraftRunSource | null;
	revision?: string;
	status: RunStatus;
	requestedBy: string;
	createdAt: string;
	startedAt: string | null;
	finishedAt: string | null;
	exitCode: number | null;
	/** Present on the detail endpoint only; history lists omit it. */
	output?: string[];
	nextSequence?: number;
	recap: HostRecap[];
}

export interface Playbook {
	path: string;
	name: string;
	category: string;
}

export interface InventoryGroup {
	name: string;
	hosts: string[];
	children: string[];
}

export interface Inventory {
	groups: InventoryGroup[];
	hosts: InventoryHost[];
}

export type InventoryHostStatus = "reachable" | "unreachable" | "unknown";

export interface InventoryHost {
	name: string;
	ip: string | null;
	os: string | null;
	osFamily: string | null;
	groups: string[];
	status: InventoryHostStatus;
	error: string | null;
	uptime: string | null;
	lastChecked: string | null;
}

export interface RepositoryStatus {
	revision: string | null;
	remoteRevision: string | null;
	lastCheckedAt: string | null;
	lastHeartbeatAt?: string | null;
	lastSynchronizedAt: string | null;
	isSynchronizing: boolean;
	isRunningPlaybook: boolean;
	isDegraded: boolean;
	error: string | null;
	/** Upstream revision waiting for the operator; Runs are refused meanwhile. */
	pendingRevision: string | null;
	/** A passkey proof was submitted and the Rebond has not answered yet. */
	isApproving: boolean;
}

export interface RevisionChanges {
	commits: { hash: string; author: string; date: string; subject: string }[];
	/** Changed files inside the watched paths. */
	files: { status: string; path: string }[];
	/** Number of changed files outside the watched paths, absent from the diff. */
	otherFiles: number;
	diff: string;
	truncated: boolean;
}

/** What the operator approves, serialized by the Rebond. */
export interface RevisionReview {
	revision: string;
	base: string;
	/** Null when the clone or the last approved revision is missing. */
	changes: RevisionChanges | null;
}

export interface PendingRevision {
	/** Serialized RevisionReview. */
	content: string;
	/** SHA-256 of the content. */
	challenge: string;
	relyingPartyId: string | null;
	/** Passkeys enrolled on the Rebond. */
	credentialIds: string[];
	/** Why the Rebond refused the previous proof. */
	error: string | null;
}

/** Pending revision whose content matches its challenge. */
export type OpenedRevision = PendingRevision & { review: RevisionReview };

/** WebAuthn assertion, base64url encoded. */
export interface RevisionProof {
	challenge: string;
	credentialId: string;
	clientData: string;
	authenticatorData: string;
	signature: string;
}

export interface DraftRunSource {
	draftId: string;
	title: string;
	branch: string;
	revision: string;
	pullRequestUrl: string | null;
}

export interface RepositoryFile {
	path: string;
	content: string | null;
	/** SHA-256 of the raw bytes, sent back on write for optimistic concurrency. */
	hash: string;
	size: number;
	isVault: boolean;
	isBinary: boolean;
	isTooLarge: boolean;
	isReadOnly: boolean;
}

export interface PublishedFiles {
	revision: string;
	files: string[];
}
