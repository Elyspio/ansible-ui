import { useState } from "react";
import { Alert, Button } from "@mui/material";
import { useRepositoryStatus } from "@/core/api/queries";
import { ApprovalDialog } from "./ApprovalDialog";

/** Shown on every page while the Rebond waits for the operator. New Runs are refused meanwhile. */
export function ApprovalBanner() {
	const { data } = useRepositoryStatus();
	if (!data?.pendingRevision) return null;
	return <PendingBanner revision={data.pendingRevision} approving={data.isApproving} />;
}

/** Unmounted once nothing is pending, so the dialog never reopens by itself for a later revision. */
function PendingBanner({ revision, approving }: { revision: string; approving: boolean }) {
	const [reviewing, setReviewing] = useState<string | null>(null);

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
				{approving
					? "Approbation transmise : le Rebond la vérifie, puis publie la révision."
					: `Nouvelle révision ${revision.slice(0, 8)} à approuver. Aucun Run possible d’ici là.`}
			</Alert>
			<ApprovalDialog
				revision={reviewing}
				approving={approving}
				onClose={() => setReviewing(null)}
			/>
		</>
	);
}
