import { expect, it } from "vite-plus/test";
import { describe, outline, reference } from "./outline";

it("keeps plays, blocks and conditions in file order", () => {
	const data = outline(`- hosts: [web, api]
  become: false
  tasks:
    - block:
        - name: Configure
          when: enabled
          ansible.builtin.template: {src: site.j2}
      rescue: [{debug: {msg: failed}}]
- hosts: db`);
	expect(data?.plays).toBe(true);
	expect(data?.entries.map((p) => p.hosts)).toEqual([["web", "api"], "db"]);
	expect(data?.entries[0]).toMatchObject({
		become: false,
		tasks: [{ block: [{ when: "enabled" }], rescue: [{ debug: { msg: "failed" } }] }],
	});
	expect(describe({ when: "enabled", name: "Configure", "ansible.builtin.template": {} })).toBe(
		"ansible.builtin.template",
	);
});
it("distinguishes included task lists and playbook imports", () => {
	expect(outline("- import_tasks: tasks/install.yml")?.plays).toBe(false);
	expect(outline("- ansible.builtin.import_playbook: site.yml")?.plays).toBe(true);
});
it.each(["", "bad: [", "vars: {}", "- &a {hosts: all}\n- *a", "- hosts: all\n---\n- hosts: web"])(
	"falls back to source for %s",
	(source) => expect(outline(source)).toBeNull(),
);
it("resolves published role and include files relative to the open file", () => {
	const path = "playbooks/web/site.yml";
	const files = [
		"playbooks/tasks/install.yml",
		"roles/nginx/tasks/main.yaml",
		"playbooks/roles/site/tasks/update.yml",
	];
	expect(
		reference(
			{ "ansible.builtin.include_tasks": { file: "../tasks/install.yml" } },
			path,
			files,
		),
	).toBe(files[0]);
	expect(reference({ role: "nginx" }, path, files)).toBe(files[1]);
	expect(reference({ import_role: { name: "site", tasks_from: "update" } }, path, files)).toBe(
		files[2],
	);
	expect(reference({ include_tasks: "{{ item }}" }, path, files)).toBeUndefined();
	expect(reference({ import_tasks: "missing.yml" }, path, files)).toBeUndefined();
	expect(
		reference({ import_playbook: "../../../playbooks/tasks/install.yml" }, path, files),
	).toBeUndefined();
});
