import { useEffect } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { qk } from "@/core/api/queries";
import type { RepositoryStatus } from "@/core/api/types";
import { ensureStarted, getRunsHub, onRecovered } from "./connection";

export function useRepositoryRealtime(): void {
	const queryClient = useQueryClient();

	useEffect(() => {
		const hub = getRunsHub();
		const onRepositoryStatusChanged = (status: RepositoryStatus) => {
			queryClient.setQueryData(qk.repository, status);
			void queryClient.invalidateQueries({ queryKey: qk.pendingRevision });
		};
		const reload = () => {
			void queryClient.invalidateQueries({ queryKey: qk.pendingRevision });
			void queryClient.invalidateQueries({ queryKey: qk.playbooks });
			void queryClient.invalidateQueries({ queryKey: qk.inventory });
			void queryClient.invalidateQueries({ queryKey: qk.files, exact: true });
		};
		const onRepositoryChanged = (status: RepositoryStatus) => {
			queryClient.setQueryData(qk.repository, status);
			reload();
		};
		const stopRecovery = onRecovered(() => {
			void queryClient.invalidateQueries({ queryKey: qk.repository });
			reload();
		});

		hub.on("repositoryStatusChanged", onRepositoryStatusChanged);
		hub.on("repositoryChanged", onRepositoryChanged);
		void ensureStarted();
		return () => {
			stopRecovery();
			hub.off("repositoryStatusChanged", onRepositoryStatusChanged);
			hub.off("repositoryChanged", onRepositoryChanged);
		};
	}, [queryClient]);
}
