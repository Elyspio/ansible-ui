import { afterEach, beforeEach, expect, it, vi } from "vite-plus/test";
import type { IRetryPolicy } from "@microsoft/signalr";

/** Stands for the server side of the hub: one start result per attempt, then success. */
const hub = vi.hoisted(() => ({
	state: "Disconnected",
	failures: 0,
	starts: 0,
	calls: [] as string[],
	policy: null as IRetryPolicy | null,
	close: () => {},
	reconnecting: () => {},
	reconnected: () => {},
}));

vi.mock("@/config/runtime", () => ({ apiBaseUrl: "" }));
vi.mock("@microsoft/signalr", async (original) => {
	const connection = {
		get state() {
			return hub.state;
		},
		start: async () => {
			hub.starts++;
			if (hub.failures-- > 0) throw new Error("replica unavailable");
			hub.state = "Connected";
		},
		invoke: async (method: string, id: string) => void hub.calls.push(`${method} ${id}`),
		onclose: (listener: () => void) => (hub.close = listener),
		onreconnecting: (listener: () => void) => (hub.reconnecting = listener),
		onreconnected: (listener: () => void) => (hub.reconnected = listener),
	};
	class HubConnectionBuilder {
		withUrl = () => this;
		configureLogging = () => this;
		withAutomaticReconnect = (policy: IRetryPolicy) => {
			hub.policy = policy;
			return this;
		};
		build = () => connection;
	}
	return { ...(await original<object>()), HubConnectionBuilder };
});

beforeEach(() => {
	vi.useFakeTimers();
	vi.resetModules();
	Object.assign(hub, { state: "Disconnected", failures: 0, starts: 0, calls: [] });
});
afterEach(() => vi.useRealTimers());

it("does not reload after an untroubled first connection", async () => {
	const { ensureStarted, onRecovered } = await import("./connection");
	const reload = vi.fn();
	onRecovered(reload);
	await ensureStarted();
	expect(reload).not.toHaveBeenCalled();
});

it("keeps trying until a replica answers, then joins the run and reloads", async () => {
	const { onRecovered, watchRun } = await import("./connection");
	const reload = vi.fn();
	onRecovered(reload);
	hub.failures = 8;
	const watching = watchRun("a");
	await vi.advanceTimersByTimeAsync(80_000);
	await watching;
	expect(hub.starts).toBe(9);
	expect(hub.calls).toEqual(["WatchRun a"]);
	expect(reload).toHaveBeenCalledTimes(1);
});

it("rejoins and reloads after an automatic reconnect that never gives up", async () => {
	const { onRecovered, watchRun } = await import("./connection");
	await watchRun("a");
	const reload = vi.fn(() => hub.calls.push("reload"));
	const unsubscribe = onRecovered(reload);
	hub.reconnecting();
	hub.reconnected();
	await vi.advanceTimersByTimeAsync(0);
	// Reloading first would lose the output sent before the group is joined.
	expect(hub.calls).toEqual(["WatchRun a", "WatchRun a", "reload"]);
	unsubscribe();
	hub.reconnecting();
	hub.reconnected();
	await vi.advanceTimersByTimeAsync(0);
	expect(reload).toHaveBeenCalledTimes(1);

	for (const previousRetryCount of [0, 1, 4, 50, 5000]) {
		const delay = hub.policy!.nextRetryDelayInMilliseconds({
			previousRetryCount,
			elapsedMilliseconds: 0,
			retryReason: new Error(),
		});
		expect(delay).toBeGreaterThanOrEqual(0);
		expect(delay).toBeLessThanOrEqual(10_000);
	}
});

it("starts again after a server close that forbids the automatic reconnect", async () => {
	const { ensureStarted, onRecovered } = await import("./connection");
	await ensureStarted();
	const reload = vi.fn();
	onRecovered(reload);
	hub.state = "Disconnected";
	hub.close();
	await vi.advanceTimersByTimeAsync(5000);
	expect(hub.state).toBe("Connected");
	expect(reload).toHaveBeenCalledTimes(1);
});
