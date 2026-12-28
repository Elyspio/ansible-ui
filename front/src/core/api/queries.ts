import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { openReview } from "@/core/webauthn/passkey";
import { http } from "./client";
import type {
	Inventory,
	PendingRevision,
	Playbook,
	PublishedFiles,
	RepositoryFile,
	RepositoryStatus,
	Run,
} from "./types";

export const qk = {
	playbooks: ["playbooks"] as const,
	runs: ["runs"] as const,
	schedules: ["runs", "schedules"] as const,
	history: ["runs", "history"] as const,
	run: (id: string) => ["runs", id] as const,
	inventory: ["inventory"] as const,
	hostVars: (host: string) => ["inventory", "hosts", host, "vars"] as const,
	repository: ["repository"] as const,
	delivery: ["delivery"] as const,
	pendingRevision: ["pending-revision"] as const,
	files: ["files"] as const,
	file: (revision: string, path: string) => ["files", revision, path] as const,
	addHostSource: (id: string | null, revision: string | undefined) =>
		["add-host-source", id, revision] as const,
};

export function usePlaybooks() {
	return useQuery({
		queryKey: qk.playbooks,
		queryFn: async () => (await http.get<Playbook[]>("/api/playbooks")).data,
		// SignalR invalidates this snapshot when the repository revision changes.
		staleTime: 60_000,
	});
}

export function useHistoryPages() {
	const take = 50;
	return useInfiniteQuery({
		queryKey: qk.history,
		initialPageParam: 0,
		refetchInterval: 30000,
		queryFn: async ({ pageParam }) =>
			(await http.get<Run[]>("/api/runs", { params: { skip: pageParam, take } })).data,
		getNextPageParam: (page, _pages, skip) => (page.length === take ? skip + take : undefined),
	});
}

export function useRuns() {
	return useQuery({
		queryKey: qk.runs,
		refetchInterval: 30000,
		queryFn: async () => (await http.get<Run[]>("/api/runs", { params: { take: 50 } })).data,
	});
}

export function useRun(id: string | undefined) {
	return useQuery({
		queryKey: qk.run(id ?? ""),
		queryFn: async () => (await http.get<Run>(`/api/runs/${id}`)).data,
		enabled: !!id,
		refetchInterval: ({ state }) =>
			state.data?.status === "Queued" || state.data?.status === "Running" ? 15000 : false,
	});
}

export function useInventory(waitForFacts = false) {
	return useQuery({
		queryKey: qk.inventory,
		queryFn: async ({ signal }) =>
			(await http.get<Inventory>("/api/inventory", { signal, timeout: 90000 })).data,
		// During a Run the API can only return the structure. Retry until a probe completes.
		refetchInterval: (query) =>
			waitForFacts &&
			!query.state.error &&
			query.state.data?.hosts.some((host) => !host.lastChecked)
				? 5000
				: 120000,
		staleTime: 60_000,
	});
}

export function useHostVars(host: string | null) {
	return useQuery({
		queryKey: qk.hostVars(host ?? ""),
		queryFn: async ({ signal }) =>
			(
				await http.get<string>(
					`/api/inventory/hosts/${encodeURIComponent(host ?? "")}/vars`,
					{ signal, timeout: 15000, responseType: "text" },
				)
			).data,
		enabled: !!host,
		retry: false,
	});
}

export function useRepositoryStatus() {
	return useQuery({
		queryKey: qk.repository,
		refetchInterval: 15000,
		queryFn: async () => (await http.get<RepositoryStatus>("/api/repository/status")).data,
	});
}

export async function fetchPendingRevision() {
	// The API answers 204 with an empty body when nothing is pending.
	const { data } = await http.get<PendingRevision | "">("/api/repository/pending");
	return data ? openReview(data) : null;
}

export function usePendingRevision(enabled: boolean, approving: boolean) {
	return useQuery({
		queryKey: qk.pendingRevision,
		queryFn: fetchPendingRevision,
		enabled,
		refetchInterval: approving ? 3000 : 30000,
	});
}

/** Files of the published Révision distante; SignalR invalidates it on a new revision. */
export function usePublishedFiles() {
	return useQuery({
		queryKey: qk.files,
		queryFn: async () => (await http.get<PublishedFiles>("/api/files")).data,
		staleTime: 60_000,
	});
}

export function usePublishedFile(revision: string | undefined, path: string | null) {
	return useQuery({
		queryKey: qk.file(revision ?? "", path ?? ""),
		queryFn: async () =>
			(await http.get<RepositoryFile>("/api/files/content", { params: { revision, path } }))
				.data,
		enabled: !!revision && !!path,
		// Immutable per revision.
		staleTime: Infinity,
	});
}
