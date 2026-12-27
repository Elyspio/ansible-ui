import { expect, it } from "vite-plus/test";
import { parseOutput, sharedDomain, summarize, withRescues } from "./output";
import type { HostRecap } from "@/core/api/types";

const stars = "*".repeat(20);
const green = (text: string) => `\u001B[0;32m${text}\u001B[0m`;
const recap = (host: string, values: Partial<HostRecap> = {}): HostRecap => ({
	host,
	ok: 1,
	changed: 0,
	unreachable: 0,
	failed: 0,
	skipped: 0,
	...values,
});

it("splits colored output by host and stops at the recap", () => {
	const hosts = parseOutput(`
PLAY [Update packages] ${stars}

TASK [Gathering Facts] ${stars}
${green("ok: [web-1.lan]")}
${green("ok: [web-2.lan]")}

TASK [apt : Upgrade [all] packages] ${stars}
changed: [web-1.lan]
skipping: [web-2.lan]

RUNNING HANDLER [Reboot] ${stars}
changed: [web-1.lan]

PLAY RECAP ${stars}
ok: [noise]
`);
	expect([...hosts.keys()]).toEqual(["web-1.lan", "web-2.lan"]);
	expect(hosts.get("web-1.lan")?.map(({ task, status }) => [task, status])).toEqual([
		["Gathering Facts", "ok"],
		["apt : Upgrade [all] packages", "changed"],
		["Reboot", "changed"],
	]);
	expect(hosts.get("web-2.lan")?.map((step) => step.status)).toEqual(["ok", "skipped"]);
	expect(hosts.get("web-1.lan")?.[0].play).toBe("Update packages");
});

it("groups loop items and delegated results under the inventory host", () => {
	const hosts = parseOutput(`TASK [Wait for guests] ${stars}
ok: [hypervisor.lan -> runner.lan(192.0.2.10)] => (item=runner.lan)
changed: [hypervisor.lan -> proxy.lan] => (item={'name': 'proxy (int)'})
skipping: [hypervisor.lan] => (item=old.lan)
failed: [hypervisor.lan] (item=dns.lan) => {"changed": false, "item": "dns.lan", "msg": "Timeout"}
`);
	expect([...hosts.keys()]).toEqual(["hypervisor.lan"]);
	expect(hosts.get("hypervisor.lan")).toEqual([
		{
			play: "",
			task: "Wait for guests",
			status: "failed",
			items: [
				{ label: "{'name': 'proxy (int)'}", status: "changed" },
				{ label: "dns.lan", status: "failed" },
			],
			details: ["Timeout"],
		},
	]);
});

it("extracts failure messages and tells ignored and unreachable hosts apart", () => {
	const hosts = parseOutput(`TASK [Check] ${stars}
fatal: [a]: UNREACHABLE! => {"changed": false, "msg": "No route to host", "unreachable": true}
fatal: [b]: FAILED! => {"changed": true, "cmd": "x", "msg": "non-zero return code", "stderr": "x: not found"}
...ignoring
fatal: [c]: FAILED! => not json
`);
	expect(hosts.get("a")?.[0]).toMatchObject({
		status: "unreachable",
		details: ["No route to host"],
	});
	expect(hosts.get("b")?.[0]).toMatchObject({
		status: "ignored",
		details: ["non-zero return code\nx: not found"],
	});
	expect(hosts.get("c")?.[0].status).toBe("failed");
});

it("keeps diffs with the following host and debug messages with the previous one", () => {
	const hosts = parseOutput(`TASK [Configure] ${stars}
[WARNING]: unrelated stderr
--- before: /etc/motd
+++ after: /etc/motd
@@ -1 +1 @@
-old

+new
\u001B[0;32m\u001B[0m

changed: [a]
ok: [b] => {
    "msg": [
        "one",
        "two"
    ]
}
ok: [c] => {
    "version": "1.2"
}
`);
	expect(hosts.get("a")?.[0].details).toEqual([
		"--- before: /etc/motd\n+++ after: /etc/motd\n@@ -1 +1 @@\n-old\n\n+new",
	]);
	expect(hosts.get("b")?.[0].details).toEqual(["one\ntwo"]);
	expect(hosts.get("c")?.[0].details).toEqual(['{\n    "version": "1.2"\n}']);
});

it("counts included files for each host and survives truncated output", () => {
	const hosts = parseOutput(`TASK [Include] ${stars}
included: /srv/tasks/for all.yml for a, b => (item=x)

TASK [Next] ${stars}
ok: [a]
changed: [b`);
	expect(hosts.get("a")?.map((step) => step.task)).toEqual(["Include", "Next"]);
	expect(hosts.get("b")).toHaveLength(1);
	expect(parseOutput("").size).toBe(0);
	expect(parseOutput("ERROR! the playbook could not be found").size).toBe(0);
});

it("marks failures absent from the recap as rescued", () => {
	const steps = parseOutput(`TASK [Try] ${stars}\nfatal: [a]: FAILED! => {"msg": "no"}`).get(
		"a",
	)!;
	expect(withRescues(steps, recap("a"))[0].status).toBe("rescued");
	expect(withRescues(steps, recap("a", { failed: 1 }))[0].status).toBe("failed");
	expect(withRescues(steps, undefined)[0].status).toBe("failed");
	const later = [...steps, { ...steps[0], task: "Later" }];
	expect(withRescues(later, recap("a", { failed: 1 })).map((step) => step.status)).toEqual([
		"rescued",
		"failed",
	]);
});

it("orders hosts by severity from the recap, or from the output without one", () => {
	const hosts = [
		recap("ok-10"),
		recap("ok-2"),
		recap("changed", { changed: 3 }),
		recap("down", { unreachable: 1 }),
		recap("broken", { failed: 1, changed: 2 }),
	];
	expect(summarize(hosts, new Map()).map(({ host, outcome }) => [host, outcome])).toEqual([
		["broken", "failed"],
		["down", "unreachable"],
		["changed", "changed"],
		["ok-2", "unchanged"],
		["ok-10", "unchanged"],
	]);
	const live = parseOutput(`TASK [T] ${stars}\nok: [a]\nchanged: [b]`);
	expect(summarize([], live)).toEqual([
		{ host: "b", outcome: "changed", changed: 1 },
		{ host: "a", outcome: "unchanged", changed: 0 },
	]);
});

it.each([
	[["db.example", "web.example"], ".example"],
	[["db.prod.lan", "web.prod.lan"], ".prod.lan"],
	[["prod.lan", "web.prod.lan"], ".lan"],
	[["db.lan", "localhost"], ""],
	[["192.0.2.1", "198.51.100.1"], ""],
	[["db.lan"], ""],
])("finds the domain shared by %j", (hosts, domain) => expect(sharedDomain(hosts)).toBe(domain));
