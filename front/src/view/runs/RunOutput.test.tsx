import { expect, it } from "vite-plus/test";
import { renderToStaticMarkup } from "react-dom/server";
import { RunOutput } from "./RunOutput";
import type { HostRecap, Run } from "@/core/api/types";

const host = (name: string, values: Partial<HostRecap> = {}): HostRecap => ({
	host: name,
	ok: 1,
	changed: 0,
	unreachable: 0,
	failed: 0,
	skipped: 0,
	...values,
});
const output = [
	`TASK [Gathering Facts] ${"*".repeat(9)}\nok: [db.lan]\nok: [web.lan]\n\n`,
	`TASK [Upgrade] ${"*".repeat(9)}\nok: [db.lan]\nfatal: [web.lan]: FAILED! => {"msg": "apt is locked"}\n`,
];
const render = (run: Partial<Run>) =>
	renderToStaticMarkup(<RunOutput run={{ output, recap: [], ...run } as Run} />);

it("opens a failed run on the failing host", () => {
	const html = render({
		status: "Failed",
		recap: [host("db.lan"), host("web.lan", { failed: 1 })],
	});
	expect(html).toContain('aria-label="Tasks of web.lan"');
	expect(html).toContain("apt is locked");
	expect(html).toContain("1 unchanged");
	expect(html).not.toContain("TASK [");
});

it("keeps the complete output while running and after a success", () => {
	expect(render({ status: "Running" })).toContain("TASK [Upgrade]");
	const html = render({ status: "Succeeded", recap: [host("db.lan"), host("web.lan")] });
	expect(html).toContain("TASK [Upgrade]");
	expect(html).toContain("2 unchanged");
});

it("shows only the terminal when no host reported", () => {
	const html = render({ status: "Failed", output: ["ERROR! playbook not found"] });
	expect(html).toContain("ERROR! playbook not found");
	expect(html).not.toContain("All hosts");
});
