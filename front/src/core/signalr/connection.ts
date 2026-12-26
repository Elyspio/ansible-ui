import {
	HttpTransportType,
	HubConnection,
	HubConnectionBuilder,
	HubConnectionState,
	LogLevel,
} from "@microsoft/signalr";
import { apiBaseUrl } from "@/config/runtime";
import { getAccessToken } from "@/core/api/client";

// Single shared connection to the runs hub; hooks register handlers and hub groups on it.
let connection: HubConnection | null = null;
let starting: Promise<void> | null = null;

// Events sent while disconnected are lost: subscribers reload their data after each recovery.
const recoveredListeners = new Set<() => void>();
let interrupted = false;

/** Runs `listener` whenever the hub works again after an interruption. Returns the unsubscribe function. */
export function onRecovered(listener: () => void): () => void {
	recoveredListeners.add(listener);
	return () => recoveredListeners.delete(listener);
}

/** Nobody listens after a sign-out or a refused access: retrying would only repeat the same failure. */
const hasSubscribers = () => recoveredListeners.size > 0 || watchedRuns.size > 0;

/** Never gives up while the page needs events. At most 10 s, spread so that the clients of a dead replica do not return together. */
export function retryDelay(previousAttempts: number): number {
	if (previousAttempts === 0) return 0;
	return Math.min(1000 * 2 ** previousAttempts, 10_000) * (0.5 + Math.random() / 2);
}

const wait = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

// `watchedRuns` is the *desired* group membership; `joined` mirrors the server's actual
// state. All group RPCs run through `chain` so watch/unwatch for the same run apply in
// call order — this makes StrictMode's mount→cleanup→mount double-invoke (WatchRun,
// UnwatchRun, WatchRun) settle deterministically in the group instead of racing out of it.
const watchedRuns = new Set<string>();
const joined = new Set<string>();
let chain: Promise<void> = Promise.resolve();

export function getRunsHub(): HubConnection {
	if (!connection) {
		connection = new HubConnectionBuilder()
			.withUrl(`${apiBaseUrl}/hubs/runs`, {
				accessTokenFactory: () => getAccessToken() ?? "",
				// Several API replicas sit behind the ingress: a negotiated connection id only exists on
				// the replica that issued it. One WebSocket request lands on a single replica, so no
				// sticky sessions are needed; the Redis backplane delivers messages from the others.
				skipNegotiation: true,
				transport: HttpTransportType.WebSockets,
			})
			.withAutomaticReconnect({
				nextRetryDelayInMilliseconds: ({ previousRetryCount }) =>
					hasSubscribers() ? retryDelay(previousRetryCount) : null,
			})
			.configureLogging(LogLevel.Warning)
			.build();
		connection.onreconnecting(() => {
			interrupted = true;
		});
		connection.onreconnected(() => onConnected());
		// The server can forbid the automatic reconnect, for example when Redis refuses a new client.
		connection.onclose(() => {
			interrupted = true;
			void wait(5000).then(() => {
				if (hasSubscribers()) return ensureStarted();
			});
		});
	}
	return connection;
}

/** Serially drives the server's group membership for one run toward `watchedRuns`. */
function reconcile(runId: string): Promise<void> {
	chain = chain
		.then(async () => {
			const hub = getRunsHub();
			if (hub.state !== HubConnectionState.Connected) return; // syncWatches() on (re)connect covers it
			const want = watchedRuns.has(runId);
			if (want && !joined.has(runId)) {
				await hub.invoke("WatchRun", runId);
				joined.add(runId);
			} else if (!want && joined.has(runId)) {
				await hub.invoke("UnwatchRun", runId);
				joined.delete(runId);
			}
		})
		.catch(() => {
			/* transient invoke failure; a later reconcile or reconnect retries */
		});
	return chain;
}

/** (Re)joins every desired run group. Called whenever the hub reaches Connected. */
async function syncWatches(): Promise<void> {
	joined.clear(); // server dropped all group membership on (re)connect
	await Promise.all([...watchedRuns].map((runId) => reconcile(runId)));
}

async function onConnected(): Promise<void> {
	await syncWatches();
	// Dropped again while joining: the next connection reloads, not this one.
	if (!interrupted || getRunsHub().state !== HubConnectionState.Connected) return;
	interrupted = false;
	for (const listener of recoveredListeners) listener();
}

/** The automatic reconnect only covers a connection that was established once. */
async function startUntilConnected(hub: HubConnection): Promise<void> {
	for (let attempt = 1; ; attempt++) {
		try {
			await hub.start();
			break;
		} catch {
			interrupted = true;
			await wait(retryDelay(attempt));
			if (!hasSubscribers()) return;
		}
	}
	await onConnected();
}

/** Resolves once the connection is truly Connected, or nobody needs it any more; safe to call repeatedly. */
export async function ensureStarted(): Promise<HubConnection> {
	const hub = getRunsHub();

	if (hub.state === HubConnectionState.Disconnected) {
		starting ??= startUntilConnected(hub).finally(() => {
			starting = null;
		});
	}
	if (starting) {
		await starting;
		return hub;
	}

	// Connecting / Reconnecting with no start promise to await (e.g. automatic
	// reconnect in flight): wait until the state settles before returning.
	while (hub.state !== HubConnectionState.Connected) {
		if (hub.state === HubConnectionState.Disconnected)
			return hasSubscribers() ? ensureStarted() : hub;
		await new Promise((resolve) => setTimeout(resolve, 50));
	}
	return hub;
}

/** Watches a run now and restores that group membership after reconnects. */
export async function watchRun(runId: string): Promise<void> {
	watchedRuns.add(runId);
	await ensureStarted();
	await reconcile(runId);
}

/** Stops watching; the actual UnwatchRun is serialized behind any pending WatchRun. */
export function unwatchRun(runId: string): void {
	watchedRuns.delete(runId);
	void reconcile(runId);
}
