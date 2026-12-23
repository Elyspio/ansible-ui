import { useState } from "react";
import { Alert, Button } from "@mui/material";
import { useRepositoryStatus } from "@/core/api/queries";
import { ApprovalDialog } from "./ApprovalDialog";

/** Shown on every page while the Rebond waits for the operator. New Runs are refused meanwhile. */
export function ApprovalBanner() {
	const { data } = useRepositoryStatus();
	// Tied to one revision: the dialog must not reopen by itself for the next one.
	const [reviewing, setReviewing] = useState<string | null>(null);
	const revision = data?.pendingRevision;
	if (!revision) return null;

	return (
		<>
			<Alert
				severity="warning"
				sx={{ borderRadius: 0 }}
				action={
					<Button color="inherit" size="small" onClick={() => setReviewing(revision)}>
						Examiner
					</Button>
				}
			>
				{data.isApproving
					? "Approbation transmise : le Rebond la vérifie, puis publie la révision."
					: `Nouvelle révision ${revision.slice(0, 8)} à approuver. Aucun Run possible d’ici là.`}
			</Alert>
			<ApprovalDialog
				open={reviewing === revision}
				approving={data.isApproving}
				onClose={() => setReviewing(null)}
			/>
		</>
	);
}
