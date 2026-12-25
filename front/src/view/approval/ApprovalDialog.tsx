import { useState } from "react";
import {
	Alert,
	Box,
	Button,
	Dialog,
	DialogActions,
	DialogContent,
	DialogTitle,
	Typography,
} from "@mui/material";
import KeyRoundedIcon from "@mui/icons-material/KeyRounded";
import { useSnackbar } from "notistack";
import { errorMessage, useApproveRevision } from "@/core/api/mutations";
import { usePendingRevision } from "@/core/api/queries";
import type { RevisionChanges, RevisionReview } from "@/core/api/types";
import { sameReview } from "@/core/webauthn/passkey";
import { mono } from "@/config/theme";
import { formatDateTime } from "@/core/format";
import { DiffView, revealInvisible } from "./DiffView";
import { EnrollPasskeyDialog } from "./EnrollPasskeyDialog";

export function ApprovalDialog({
	revision,
	approving,
	onClose,
}: {
	/** Revision the operator opened. Closed when null. */
	revision: string | null;
	approving: boolean;
	onClose: () => void;
}) {
	const open = revision !== null;
	const { data, error } = usePendingRevision(open, approving);
	// Frozen while the dialog is open: a refresh must never replace what the operator is reading.
	const [review, setReview] = useState<RevisionReview | null>(null);
	if (open && !review && data?.review.revision === revision) setReview(data.review);
	if (!open && review) setReview(null);
	const changed =
		!!data && (review ? !sameReview(review, data.review) : data.review.revision !== revision);
	const enrolled = !!data?.credentialIds.length;
	const approve = useApproveRevision();
	const { enqueueSnackbar } = useSnackbar();
	const [enrolling, setEnrolling] = useState(false);

	const submit = () => {
		if (!review) return;
		approve.mutate(review, {
			onError: (failure) =>
				enqueueSnackbar(`Approbation impossible : ${errorMessage(failure)}`, {
					variant: "error",
				}),
		});
	};

	return (
		<Dialog open={open} onClose={onClose} fullWidth maxWidth="lg">
			<DialogTitle>
				Approuver une révision
				{review && (
					<Typography sx={{ color: "text.secondary", ...mono, fontSize: 12.5 }}>
						{review.base.slice(0, 12)} → {review.revision.slice(0, 12)}
					</Typography>
				)}
			</DialogTitle>
			<DialogContent sx={{ display: "grid", gap: 2, alignContent: "start" }}>
				{error && <Alert severity="error">{errorMessage(error)}</Alert>}
				{changed && (
					<Alert severity="warning">
						La révision ou ses modifications ont changé. Fermez cette fenêtre, puis
						relisez-les.
					</Alert>
				)}
				{data?.error && !approving && (
					<Alert severity="error">
						Le Rebond a refusé la dernière approbation : {data.error}
					</Alert>
				)}
				{review && !enrolled && (
					<Alert
						severity="info"
						action={
							<Button color="inherit" size="small" onClick={() => setEnrolling(true)}>
								Créer une passkey
							</Button>
						}
					>
						Aucune passkey n’est enregistrée sur le Rebond.
					</Alert>
				)}
				{review &&
					(review.changes ? (
						<Changes changes={review.changes} />
					) : (
						<Alert severity="warning">
							Comparaison impossible sur le Rebond. Comparez les révisions dans la
							forge avant d’approuver.
						</Alert>
					))}
			</DialogContent>
			<DialogActions sx={{ px: 3, pb: 2.5 }}>
				<Button color="inherit" onClick={onClose}>
					Fermer
				</Button>
				<Button
					variant="contained"
					startIcon={<KeyRoundedIcon />}
					disabled={!review || changed || !enrolled}
					loading={approve.isPending || approving}
					onClick={submit}
				>
					Approuver
				</Button>
			</DialogActions>
			<EnrollPasskeyDialog open={enrolling} onClose={() => setEnrolling(false)} />
		</Dialog>
	);
}

function Changes({ changes }: { changes: RevisionChanges }) {
	return (
		<>
			{changes.truncated && (
				<Alert severity="warning">
					Liste ou diff tronqué. Lisez la suite dans la forge avant d’approuver.
				</Alert>
			)}
			<Box component="ul" sx={{ m: 0, pl: 2.5 }}>
				{changes.commits.map((commit) => (
					<Typography key={commit.hash} component="li" sx={{ fontSize: 13 }}>
						<Box component="code">{commit.hash.slice(0, 8)}</Box>{" "}
						{revealInvisible(commit.subject)}
						<Box component="span" sx={{ color: "text.secondary" }}>
							{" "}
							· {revealInvisible(commit.author)}, {formatDateTime(commit.date)}
						</Box>
					</Typography>
				))}
			</Box>
			<Typography sx={{ color: "text.secondary", fontSize: 13 }}>
				{changes.files.length} fichier(s) surveillé(s) modifié(s)
				{changes.otherFiles > 0 &&
					`, ${changes.otherFiles} autre(s) hors des chemins surveillés, absent(s) du diff`}
			</Typography>
			<DiffView diff={changes.diff} />
		</>
	);
}
