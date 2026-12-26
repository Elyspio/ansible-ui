import { beforeEach, expect, it, vi } from "vite-plus/test";
import { QueryClient } from "@tanstack/react-query";
import { qk } from "@/core/api/queries";
import { followRepository } from "./followRepository";

const handlers = vi.hoisted(() => new Map<string, (status: object) => void>());
vi.mock("@/core/api/queries", () => ({
	qk: {
		repository: ["repository"],
		pendingRevision: ["pending-revision"],
		playbooks: ["playbooks"],
		inventory: ["inventory"],
		files: ["files"],
	},
}));
vi.mock("./connection", () => ({
	ensureStarted: async () => {},
	onRecovered: () => () => {},
	getRunsHub: () => ({
		on: (name: string, handler: (status: object) => void) => handlers.set(name, handler),
		off: (name: string) => handlers.delete(name),
	}),
}));

let client: QueryClient;
const stale = (key: readonly string[]) => client.getQueryState(key)?.isInvalidated;
const load = () =>
	[qk.playbooks, qk.inventory, qk.files].forEach((key) => client.setQueryData(key, []));
const settle = () => new Promise((resolve) => setTimeout(resolve, 5));

beforeEach(() => {
	client = new QueryClient();
	load();
});

it("reloads when only the polled status shows the new revision", async () => {
	const stop = followRepository(client);
	client.setQueryData(qk.repository, { revision: "a" });
	await settle();
	expect(stale(qk.playbooks)).toBe(false);

	client.setQueryData(qk.repository, { revision: "a", isSynchronizing: true });
	await settle();
	expect(stale(qk.playbooks)).toBe(false);

	client.setQueryData(qk.repository, { revision: "b" });
	await settle();
	expect([qk.playbooks, qk.inventory, qk.files].map(stale)).toEqual([true, true, true]);

	stop();
	load();
	client.setQueryData(qk.repository, { revision: "c" });
	await settle();
	expect(stale(qk.playbooks)).toBe(false);
});

it("reloads once for a revision announced by an event", async () => {
	followRepository(client);
	client.setQueryData(qk.repository, { revision: "a" });
	await settle();
	const invalidate = vi.spyOn(client, "invalidateQueries");
	handlers.get("repositoryChanged")!({ revision: "b" });
	await settle();
	expect(invalidate.mock.calls.filter(([f]) => f?.queryKey === qk.playbooks)).toHaveLength(1);
});
