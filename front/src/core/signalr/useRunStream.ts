import { useEffect } from "react";
import { getRunsHub, unwatchRun, watchRun } from "./connection";

import { useQueryClient } from "@tanstack/react-query";
import { qk } from "@/core/api/queries";
import type { Run } from "@/core/api/types";

/** Persisted output is authoritative. Ignore duplicate chunks and repair gaps over REST. */
export function useRunStream(runId: string | undefined): void {
	const cache = useQueryClient();
	useEffect(() => {
		if (!runId) return;
		const hub = getRunsHub();
		const queryKey = qk.run(runId);
		const refresh = () => cache.invalidateQueries({ queryKey });
		const handler = (id: string, chunk: string, sequence: number, count: number) => {
			if (id.toLowerCase() !== runId.toLowerCase()) return;
			const current = cache.getQueryData<Run>(queryKey);
			const output = current?.output ?? [];
			const next = current?.nextSequence ?? output.length;
			if (!current || sequence > next || !Number.isInteger(sequence)) {
				void refresh();
			} else if (sequence === next) {
				cache.setQueryData(queryKey, {
					...current,
					nextSequence: sequence + count,
					output: [...output, chunk],
				});
			}
		};
		hub.on("runOutput", handler);
		void watchRun(runId)
			.then(refresh)
			.catch(() => {
				// Periodic REST refresh also covers a prolonged disconnection.
			});
		return () => {
			hub.off("runOutput", handler);
			unwatchRun(runId);
		};
	}, [runId, cache]);
}
