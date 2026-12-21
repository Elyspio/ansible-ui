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

/** Inventory of a Brouillon as Ansible parses it; mirrors InventoryValidation. Never carries vars. */
export interface InventoryValidation {
	valid: boolean;
	error: string | null;
	groups: InventoryGroup[];
	hosts: string[];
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
	lastSynchronizedAt: string | null;
	isSynchronizing: boolean;
	isRunningPlaybook: boolean;
	isDegraded: boolean;
	error: string | null;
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
