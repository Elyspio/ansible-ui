import { useMutation, useQueryClient } from "@tanstack/react-query";
import { http } from "./client";
import { passkeyError, signApproval } from "@/core/webauthn/passkey";
import { fetchPendingRevision, qk } from "./queries";
import type { RepositoryStatus, Run } from "./types";

export interface SubmitRunRequest {
	playbook: string;
	limit: string | null;
	check: boolean;
	diff: boolean;
}

export function useSubmitRun() {
	const qc = useQueryClient();
	return useMutation({
		mutationFn: async (request: SubmitRunRequest) =>
			(await http.post<Run>("/api/runs", request)).data,
		onSuccess: () => void qc.invalidateQueries({ queryKey: qk.runs }),
	});
}

export function useCancelRun() {
	const qc = useQueryClient();
	return useMutation({
		mutationFn: async (id: string) => await http.post(`/api/runs/${id}/cancel`),
		onSuccess: (_, id) => {
			void qc.invalidateQueries({ queryKey: qk.runs });
			void qc.invalidateQueries({ queryKey: qk.run(id) });
		},
	});
}

export function useRepeatRun() {
	const qc = useQueryClient();
	return useMutation({
		mutationFn: async (run: Run) =>
			(
				await http.post<Run>(`/api/runs/${run.id}/repeat`, {
					playbook: run.playbook,
					...run.options,
				})
			).data,
		onSuccess: (run) => {
			qc.setQueryData(qk.run(run.id), run);
			void qc.invalidateQueries({ queryKey: qk.runs });
		},
	});
}

export function useSynchronizeRepository() {
	const qc = useQueryClient();
	return useMutation({
		mutationFn: async () =>
			(await http.post<RepositoryStatus>("/api/repository/synchronize")).data,
		onSuccess: () => {
			void qc.invalidateQueries({ queryKey: qk.repository });
			void qc.invalidateQueries({ queryKey: qk.playbooks });
			void qc.invalidateQueries({ queryKey: qk.inventory });
			void qc.invalidateQueries({ queryKey: qk.files, exact: true });
		},
	});
}

/** Approves the revision the operator reviewed, never a later one. */
export function useApproveRevision() {
	const qc = useQueryClient();
	return useMutation({
		mutationFn: async (reviewed: string) => {
			// The Rebond renews its challenge regularly: sign the current one.
			const pending = await qc.fetchQuery({
				queryKey: qk.pendingRevision,
				queryFn: fetchPendingRevision,
				staleTime: 0,
			});
			if (pending?.revision !== reviewed)
				throw new Error("la révision a changé, relisez les modifications");
			let proof;
			try {
				proof = await signApproval(pending);
			} catch (error) {
				throw passkeyError(error);
			}
			return (await http.post<RepositoryStatus>("/api/repository/approve", proof)).data;
		},
		onSuccess: (status) => qc.setQueryData(qk.repository, status),
		onError: () => void qc.invalidateQueries({ queryKey: qk.pendingRevision }),
	});
}

/** API error message carried in `{ error }` bodies, falling back to the transport message. */
export function errorMessage(error: unknown): string {
	if (typeof error === "object" && error !== null && "response" in error) {
		const data = (error as { response?: { data?: unknown } }).response?.data;
		if (typeof data === "object" && data !== null && "error" in data)
			return String((data as { error: unknown }).error);
	}
	return error instanceof Error ? error.message : String(error);
}
