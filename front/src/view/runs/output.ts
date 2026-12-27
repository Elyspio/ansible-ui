import type { HostRecap } from "@/core/api/types";

export type StepStatus =
	| "ok"
	| "changed"
	| "skipped"
	| "failed"
	| "unreachable"
	| "ignored"
	| "rescued";

/** Loop item whose result deserves a line of its own. */
export interface StepItem {
	label: string;
	status: StepStatus;
}

/** Result of one task on one host. */
export interface Step {
	play: string;
	task: string;
	status: StepStatus;
	/** Changed and failed loop items; the complete output lists the others. */
	items: StepItem[];
	/** Diffs, messages and errors. May contain ANSI colors. */
	details: string[];
}

export type HostOutcome = "failed" | "unreachable" | "changed" | "unchanged";

export interface HostSummary {
	host: string;
	outcome: HostOutcome;
	changed: number;
}

// eslint-disable-next-line no-control-regex -- ESC is exactly what we're matching
const ansi = /\u001B\[[0-9;]*m/g;
const banner = /^(PLAY|TASK|RUNNING HANDLER|CLEANUP TASK)(?: \[(.*)\])?.*? \*{3,}$/;
const result = /^(ok|changed|skipping|failed|fatal): \[([^\]\s]+)(?: -> [^\]]+)?\](.*)$/;
const included = /^included: .+ for (.+?)(?: => \(item=.*\))?$/;
const loopItem = /\(item=(.*?)\)(?= => |\s*$)/;

// A loop prints one line per item: the most severe one decides for the task.
const severity: StepStatus[] = [
	"skipped",
	"ok",
	"changed",
	"rescued",
	"ignored",
	"unreachable",
	"failed",
];

function statusOf(word: string, rest: string): StepStatus {
	if (word === "ok" || word === "changed") return word;
	if (word === "skipping") return "skipped";
	return rest.startsWith(": UNREACHABLE!") ? "unreachable" : "failed";
}

/** What a person needs from a JSON result, or the JSON itself when it has no message. */
function readable(json: string): string {
	try {
		const data: unknown = JSON.parse(json);
		if (typeof data !== "object" || data === null) return json;
		const fields = data as Record<string, unknown>;
		const parts = [fields.msg, fields.stderr, fields.module_stderr]
			.map((part) =>
				Array.isArray(part) && part.every((line) => typeof line === "string")
					? part.join("\n")
					: part,
			)
			.filter((part): part is string => typeof part === "string" && part.trim() !== "")
			.map((part) => part.trim());
		return parts.length > 0 ? [...new Set(parts)].join("\n") : json;
	} catch {
		return json;
	}
}

/**
 * Splits the output of Ansible's default callback into the steps of each host.
 * Unknown lines are skipped, never guessed: warnings come from stderr and land anywhere.
 */
export function parseOutput(text: string): Map<string, Step[]> {
	const hosts = new Map<string, Step[]>();
	const lines = text.split("\n");
	let play = "";
	let task = "";
	let current = new Map<string, Step>();
	let last: Step | undefined;
	// A diff precedes the result line of its host.
	let diff: string[] | null = null;

	const stepFor = (host: string, status: StepStatus): Step => {
		let step = current.get(host);
		if (!step) {
			step = { play, task, status, items: [], details: [] };
			current.set(host, step);
			const steps = hosts.get(host);
			if (steps) steps.push(step);
			else hosts.set(host, [step]);
		} else if (severity.indexOf(status) > severity.indexOf(step.status)) {
			step.status = status;
		}
		return step;
	};

	for (let index = 0; index < lines.length; index++) {
		const raw = lines[index].trimEnd();
		const line = raw.replace(ansi, "").trimEnd();
		if (line.startsWith("PLAY RECAP")) break;

		const header = banner.exec(line);
		if (header) {
			if (header[1] === "PLAY") play = header[2] ?? "";
			task = header[1] === "PLAY" ? "" : (header[2] ?? "");
			current = new Map();
			last = undefined;
			diff = null;
			continue;
		}
		if (!task) continue;

		const match = result.exec(line);
		if (match) {
			const [, word, host, rest] = match;
			const status = statusOf(word, rest);
			const step = stepFor(host, status);
			last = step;
			if (diff) {
				// Blank lines may still hold color codes.
				while (diff.at(-1)?.replace(ansi, "").trim() === "") diff.pop();
				step.details.push(diff.join("\n"));
			}
			diff = null;

			const item = loopItem.exec(rest);
			if (item && status !== "ok" && status !== "skipped")
				step.items.push({ label: item[1], status });

			const start = rest.indexOf("=> {");
			if (start >= 0) {
				let json = rest.slice(start + 3);
				// Pretty-printed results (debug) close with a brace in the first column.
				if (json === "{")
					while (index + 1 < lines.length) {
						const next = lines[++index].replace(ansi, "").trimEnd();
						json += `\n${next}`;
						if (next === "}") break;
					}
				step.details.push(readable(json));
			}
			continue;
		}

		const include = included.exec(line);
		if (include) {
			for (const host of include[1].split(", ")) stepFor(host, "ok");
			continue;
		}

		if (line === "...ignoring" && last) {
			if (last.status === "failed" || last.status === "unreachable") last.status = "ignored";
			continue;
		}

		if (diff) diff.push(raw);
		else if (line.startsWith("--- ")) diff = [raw];
	}
	return hosts;
}

/**
 * A failure that the recap does not count was handled by a rescue block. A real failure ends the
 * host, so the counted ones are the last.
 */
export function withRescues(steps: Step[], recap: HostRecap | undefined): Step[] {
	if (!recap) return steps;
	let rescued = steps.filter((step) => step.status === "failed").length - recap.failed;
	return steps.map((step) =>
		step.status === "failed" && rescued-- > 0 ? { ...step, status: "rescued" } : step,
	);
}

const outcomes: HostOutcome[] = ["failed", "unreachable", "changed", "unchanged"];

/** Hosts by severity. The recap is authoritative; the output covers a Run without one. */
export function summarize(recap: HostRecap[], steps: Map<string, Step[]>): HostSummary[] {
	const hosts =
		recap.length > 0
			? recap
			: [...steps].map(([host, list]) => {
					const count = (status: StepStatus) =>
						list.filter((step) => step.status === status).length;
					return {
						host,
						changed: count("changed"),
						failed: count("failed"),
						unreachable: count("unreachable"),
					};
				});
	return hosts
		.map(({ host, changed, failed, unreachable }): HostSummary => ({
			host,
			changed,
			outcome:
				failed > 0
					? "failed"
					: unreachable > 0
						? "unreachable"
						: changed > 0
							? "changed"
							: "unchanged",
		}))
		.sort(
			(left, right) =>
				outcomes.indexOf(left.outcome) - outcomes.indexOf(right.outcome) ||
				left.host.localeCompare(right.host, undefined, { numeric: true }),
		);
}

/** Domain shared by every host, with its leading dot; empty when names have nothing in common. */
export function sharedDomain(hosts: string[]): string {
	if (hosts.length < 2 || hosts.some((host) => /^[\d.]+$|:/.test(host))) return "";
	const names = hosts.map((host) => host.split("."));
	const shared: string[] = [];
	// Always leave the first label.
	for (let depth = 1; names.every((labels) => labels.length > depth); depth++) {
		const label = names[0][names[0].length - depth];
		if (!names.every((labels) => labels[labels.length - depth] === label)) break;
		shared.unshift(label);
	}
	return shared.length > 0 ? `.${shared.join(".")}` : "";
}
