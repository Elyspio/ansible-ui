import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { passkeyError, sha256, signChallenge } from "@/core/webauthn/passkey";
import { qk } from "@/core/api/queries";
import { http } from "@/core/api/client";
import type { Run } from "@/core/api/types";

export interface ScheduleProfile {
	id: string;
	playbook: string;
	limit: string | null;
	everyHours: number;
	offsetMinutes: number;
	timeoutMinutes: number;
}

export interface Schedule {
	profile: ScheduleProfile;
	paused: boolean;
	next: string;
	blocked: string | null;
	skippedAt: string | null;
	reason: string | null;
	history: Pick<Run, "id" | "status" | "createdAt">[];
	overdue: boolean;
}

/** What the Rebond accepts in a change. */
export interface ScheduleEditing {
	audience: string;
	playbooks: string[];
	/** Allowed targets. The empty string is the whole inventory. */
	limits: string[];
	relyingPartyId: string;
	credentialIds: string[];
}

export interface Schedules {
	schedules: Schedule[];
	/** 0 until the Rebond reports its schedules. */
	version: number;
	/** Null when the Rebond has no enrolled passkey. */
	editing: ScheduleEditing | null;
	/** Answer of the Rebond to the last change. */
	outcome: { challenge: string; error: string | null } | null;
	/** A signed change waits for the Rebond. */
	changing: boolean;
}

export type ScheduleChange =
	| { action: "create" | "update"; id: string; profile: ScheduleProfile }
	| { action: "delete"; id: string; profile: null };

const LIFETIME = 10 * 60_000;
const POLL = 1500;

const fetchSchedules = async () => (await http.get<Schedules>("/api/schedules")).data;

export function useSchedules() {
	return useQuery({
		queryKey: qk.schedules,
		queryFn: fetchSchedules,
		refetchInterval: 30000,
	});
}

export function usePauseSchedule(id: string) {
	const qc = useQueryClient();
	return useMutation({
		mutationFn: async (paused: boolean) =>
			await http.put("/api/schedules/" + encodeURIComponent(id), { paused }),
		onSettled: () => qc.invalidateQueries({ queryKey: qk.schedules }),
	});
}

/**
 * Signs one change of the schedules the operator saw. The version makes the proof single-use, and the Rebond
 * alone verifies it.
 */
export async function signScheduleChange(
	change: ScheduleChange,
	{ version, editing }: Pick<Schedules, "version" | "editing">,
) {
	if (!editing) throw new Error("The Rebond accepts no schedule change");
	const content = JSON.stringify({
		purpose: "ansible-ui/change-schedule/v1",
		audience: editing.audience,
		version,
		expires: new Date(Date.now() + LIFETIME).toISOString(),
		nonce: crypto.randomUUID(),
		action: change.action,
		id: change.id,
		profile: change.profile,
	});
	return { content, proof: await signChallenge(await sha256(content), editing) };
}

/** Settles when the Rebond has applied or refused the change. It answers between two Runs. */
export function useChangeSchedule(options: {
	onSuccess: (change: ScheduleChange) => void;
	onError: (error: unknown) => void;
}) {
	const qc = useQueryClient();
	return useMutation({
		mutationFn: async ({ change, seen }: { change: ScheduleChange; seen: Schedules }) => {
			let signed;
			try {
				signed = await signScheduleChange(change, seen);
			} catch (error) {
				throw passkeyError(error);
			}
			await http.post("/api/schedules/changes", signed);
			for (const end = Date.now() + LIFETIME; Date.now() < end;) {
				await new Promise((resolve) => setTimeout(resolve, POLL));
				// A replica may be restarting: the next one knows the answer.
				const current = await fetchSchedules().catch(() => null);
				if (current?.outcome?.challenge !== signed.proof.challenge) continue;
				if (current.outcome.error)
					throw new Error(`refused by the Rebond: ${current.outcome.error}`);
				return change;
			}
			throw new Error("no answer from the Rebond, check the list before you retry");
		},
		onSuccess: options.onSuccess,
		onError: options.onError,
		onSettled: () => qc.invalidateQueries({ queryKey: qk.schedules }),
	});
}
