import { useEffect } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { followRepository } from "./followRepository";

export function useRepositoryRealtime(): void {
	const queryClient = useQueryClient();
	useEffect(() => followRepository(queryClient), [queryClient]);
}
