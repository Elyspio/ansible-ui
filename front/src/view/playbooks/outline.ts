import { parseDocument, stringify } from "yaml";

export type Fields = Record<string, unknown>;
export const sections = {
	pre_tasks: "Pre-tasks",
	roles: "Roles",
	tasks: "Tasks",
	post_tasks: "Post-tasks",
	handlers: "Handlers",
	block: "Block",
	rescue: "Rescue",
	always: "Always",
};
export function fields(value: unknown): Fields {
	return value && typeof value === "object" && !Array.isArray(value) ? (value as Fields) : {};
}
export function display(value: unknown): string {
	if (value === undefined) return "";
	return typeof value === "string" ? value : stringify(value).trimEnd();
}

const directives = new Set([
	"name",
	"when",
	"tags",
	"notify",
	"become",
	"become_user",
	"become_method",
	"vars",
	"register",
	"loop",
	"loop_control",
	"delegate_to",
	"delegate_facts",
	"run_once",
	"changed_when",
	"failed_when",
	"ignore_errors",
	"ignore_unreachable",
	"environment",
	"args",
	"listen",
	"check_mode",
	"no_log",
	"until",
	"retries",
	"delay",
	"async",
	"poll",
	"connection",
	"remote_user",
	"any_errors_fatal",
	"timeout",
	"diff",
	"throttle",
	"collections",
	"module_defaults",
	...Object.keys(sections),
]);
export function describe(entry: Fields) {
	const module = Object.keys(entry).find(
		(key) => !directives.has(key) && !key.startsWith("with_"),
	);
	return module ?? (Array.isArray(entry.block) ? "block" : "");
}

export function outline(source: string) {
	try {
		const doc = parseDocument(source, { prettyErrors: false });
		if (doc.errors.length) return null;
		// Never expand aliases or evaluate templates and custom Ansible tags.
		const rows: unknown = doc.toJS({ maxAliasCount: 0 });
		if (
			!Array.isArray(rows) ||
			!rows.length ||
			!rows.every((row) => Object.keys(fields(row)).length)
		)
			return null;
		const entries = rows.map(fields);
		return {
			entries,
			plays: entries.some(
				(row) =>
					"hosts" in row ||
					"import_playbook" in row ||
					"ansible.builtin.import_playbook" in row,
			),
		};
	} catch {
		return null;
	}
}

function relative(base: string, target: string) {
	const parts = base.split("/").filter(Boolean);
	for (const part of target.split("/")) {
		if (part === "..") {
			if (!parts.length) return null;
			parts.pop();
		} else if (part && part !== ".") parts.push(part);
	}
	return parts.join("/");
}

// Only navigate to exact paths listed for this revision. Dynamic references stay visible as text.
export function reference(entry: Fields, path: string, files: readonly string[]) {
	const key = describe(entry);
	const action = key.replace(/^ansible\.(builtin|legacy)\./, "");
	const value = entry[key];
	const options = fields(value);
	const role = ["role", "include_role", "import_role"].includes(action);
	if (!role && !["include", "include_tasks", "import_tasks", "import_playbook"].includes(action))
		return;
	const name = typeof value === "string" ? value : role ? options.name : options.file;
	if (typeof name !== "string" || !name || name.startsWith("/") || name.includes("{")) return;
	const dir = path.split("/").slice(0, -1).join("/");
	const from = options.tasks_from ?? entry.tasks_from ?? "main";
	if (typeof from !== "string" || from.includes("{")) return;
	const target = role ? "roles/" + name + "/tasks/" + from : name;
	const bases = role ? [dir, "playbooks", ""] : [dir];
	for (const base of bases) {
		const file = relative(base, target);
		if (!file) continue;
		for (const candidate of role ? [file, file + ".yml", file + ".yaml"] : [file]) {
			if (files.includes(candidate)) return candidate;
		}
	}
}
