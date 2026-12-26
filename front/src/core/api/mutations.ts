import { useMutation, useQueryClient } from "@tanstack/react-query";
import { http } from "./client";
import { passkeyError, signApproval } from "@/core/webauthn/passkey";
import { fetchPendingRevision, qk } from "./queries";
import type { RepositoryStatus, RevisionReview, Run } from "./types";

export interface SubmitRunRequest {
	/** From createSubmission: the API queues a given id only once. */
	id: string;
	playbook: string;
	limit: string | null;
	check: boolean;
	diff: boolean;
}

// A replica cut from the network never answers. Repeating with the same id is safe.
const submitTimeout = { timeout: 30_000 };

export function useSubmitRun() {
	const qc = useQueryClient();
	return useMutation({
		mutationFn: async (request: SubmitRunRequest) =>
			(await http.post<Run>("/api/runs", request, submitTimeout)).data,
		// Also after an error: the Run may be queued although its answer was lost.
		onSettled: () => void qc.invalidateQueries({ queryKey: qk.runs }),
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
		mutationFn: async ({ run, id }: { run: Run; id: string }) =>
			(
				await http.post<Run>(
					`/api/runs/${run.id}/repeat`,
					{ id, playbook: run.playbook, ...run.options },
					submitTimeout,
				)
			).data,
		onSuccess: (run) => qc.setQueryData(qk.run(run.id), run),
		onSettled: () => void qc.invalidateQueries({ queryKey: qk.runs }),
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

/** Approves the changes the operator reviewed, never others. */
export function useApproveRevision() {
	const qc = useQueryClient();
	return useMutation({
		mutationFn: async (reviewed: RevisionReview) => {
			// The Rebond renews its challenge regularly: sign the current one.
			const pending = await qc.fetchQuery({
				queryKey: qk.pendingRevision,
				queryFn: fetchPendingRevision,
				staleTime: 0,
			});
			let proof;
			try {
				proof = await signApproval(reviewed, pending);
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
