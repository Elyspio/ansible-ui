import type { QueryClient } from "@tanstack/react-query";
import { qk } from "@/core/api/queries";
import type { RepositoryStatus } from "@/core/api/types";
import { ensureStarted, getRunsHub, onRecovered } from "./connection";

/**
 * Keeps the published repository data fresh. Events are best effort and one can be lost without any
 * disconnection (Redis failover), so a new revision seen by the polled status reloads as well.
 * Returns the unsubscribe function.
 */
export function followRepository(client: QueryClient): () => void {
	const hub = getRunsHub();
	const cached = () => client.getQueryData<RepositoryStatus>(qk.repository)?.revision;
	let revision = cached();

	const reload = () => {
		void client.invalidateQueries({ queryKey: qk.pendingRevision });
		void client.invalidateQueries({ queryKey: qk.playbooks });
		void client.invalidateQueries({ queryKey: qk.schedules });
		void client.invalidateQueries({ queryKey: qk.inventory });
		void client.invalidateQueries({ queryKey: qk.files, exact: true });
	};
	const onRepositoryStatusChanged = (status: RepositoryStatus) => {
		client.setQueryData(qk.repository, status);
		void client.invalidateQueries({ queryKey: qk.schedules });
		void client.invalidateQueries({ queryKey: qk.pendingRevision });
	};
	const onRepositoryChanged = (status: RepositoryStatus) => {
		revision = status.revision;
		client.setQueryData(qk.repository, status);
		reload();
	};

	hub.on("repositoryStatusChanged", onRepositoryStatusChanged);
	hub.on("repositoryChanged", onRepositoryChanged);
	const stopRecovery = onRecovered(() => {
		void client.invalidateQueries({ queryKey: qk.repository });
		reload();
	});
	const stopCache = client.getQueryCache().subscribe(({ query }) => {
		if (query.queryKey[0] !== qk.repository[0]) return;
		const next = cached();
		if (next === undefined || next === revision) return;
		const first = revision === undefined;
		revision = next;
		if (!first) reload();
	});
	void ensureStarted();
	return () => {
		stopCache();
		stopRecovery();
		hub.off("repositoryStatusChanged", onRepositoryStatusChanged);
		hub.off("repositoryChanged", onRepositoryChanged);
	};
}
