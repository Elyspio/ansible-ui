import { afterEach, beforeEach, expect, it, vi } from "vite-plus/test";
import type { IRetryPolicy } from "@microsoft/signalr";

/** Stands for the server side of the hub: one start result per attempt, then success. */
const hub = vi.hoisted(() => ({
	state: "Disconnected",
	failures: 0,
	starts: 0,
	calls: [] as string[],
	answer: async () => {},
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
		invoke: (method: string, id: string) => {
			hub.calls.push(`${method} ${id}`);
			return hub.answer();
		},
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
	Object.assign(hub, {
		state: "Disconnected",
		failures: 0,
		starts: 0,
		calls: [],
		answer: async () => {},
	});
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

	// Run "a" is still watched.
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

it("reloads after the last connection when others drop while joining the run", async () => {
	const { onRecovered, watchRun } = await import("./connection");
	const reload = vi.fn();
	onRecovered(reload);
	await watchRun("a");
	let dropped: (error: Error) => void = () => {};
	hub.answer = () => new Promise((_, reject) => (dropped = reject));

	// The server closes for good while the rejoin of an automatic reconnect is pending.
	hub.reconnecting();
	hub.reconnected();
	await vi.advanceTimersByTimeAsync(0);
	hub.state = "Disconnected";
	hub.close();
	dropped(new Error("closed"));
	await vi.advanceTimersByTimeAsync(1000);
	expect(reload).not.toHaveBeenCalled();

	// The new connection drops during its own rejoin, and reconnects.
	await vi.advanceTimersByTimeAsync(4000);
	hub.state = "Reconnecting";
	hub.reconnecting();
	dropped(new Error("dropped"));
	await vi.advanceTimersByTimeAsync(0);
	expect(reload).not.toHaveBeenCalled();

	hub.answer = async () => {};
	hub.state = "Connected";
	hub.reconnected();
	await vi.advanceTimersByTimeAsync(0);
	expect(reload).toHaveBeenCalledTimes(1);
});

it("stops retrying once nobody listens, and starts again for a new subscriber", async () => {
	const { ensureStarted, onRecovered } = await import("./connection");
	const unsubscribe = onRecovered(vi.fn());
	hub.failures = 1000;
	const starting = ensureStarted();
	await vi.advanceTimersByTimeAsync(30_000);
	expect(hub.starts).toBeGreaterThan(3);
	unsubscribe();
	await vi.advanceTimersByTimeAsync(10_000);
	await starting;
	const attempts = hub.starts;
	await vi.advanceTimersByTimeAsync(600_000);
	expect(hub.starts).toBe(attempts);

	hub.failures = 0;
	onRecovered(vi.fn());
	await ensureStarted();
	expect(hub.state).toBe("Connected");
});
