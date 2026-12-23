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
import { useMutation } from "@tanstack/react-query";
import { useAuth } from "@/core/auth/useAuth";
import { createApprovalPasskey, passkeyError } from "@/core/webauthn/passkey";
import { errorMessage } from "@/core/api/mutations";

/** Creates a passkey and shows the entry to install on the Rebond. Nothing is sent to the API. */
export function EnrollPasskeyDialog({ open, onClose }: { open: boolean; onClose: () => void }) {
	const { user } = useAuth();
	const create = useMutation({
		mutationFn: async () => {
			try {
				return await createApprovalPasskey(user.name);
			} catch (error) {
				throw passkeyError(error);
			}
		},
	});
	const entry = create.data && JSON.stringify(create.data, null, 2);
	const close = () => {
		create.reset();
		onClose();
	};

	return (
		<Dialog open={open} onClose={close} fullWidth maxWidth="sm">
			<DialogTitle>Passkey d’approbation</DialogTitle>
			<DialogContent sx={{ display: "grid", gap: 2 }}>
				<Typography>
					Cette passkey sert uniquement à approuver les révisions. Le Rebond l’accepte
					après son ajout manuel dans Approval.Credentials de sa configuration, puis le
					redémarrage du service.
				</Typography>
				{create.error && (
					<Alert severity="error">
						Création impossible : {errorMessage(create.error)}
					</Alert>
				)}
				{entry && (
					<Box
						component="pre"
						sx={{
							m: 0,
							p: 1.5,
							bgcolor: "background.raised",
							borderRadius: 1,
							fontSize: 12,
							whiteSpace: "pre-wrap",
							overflowWrap: "anywhere",
						}}
					>
						{entry}
					</Box>
				)}
			</DialogContent>
			<DialogActions sx={{ px: 3, pb: 2.5 }}>
				<Button color="inherit" onClick={close}>
					Fermer
				</Button>
				{entry ? (
					<Button
						variant="contained"
						onClick={() => void navigator.clipboard.writeText(entry)}
					>
						Copier
					</Button>
				) : (
					<Button
						variant="contained"
						loading={create.isPending}
						onClick={() => create.mutate()}
					>
						Créer la passkey
					</Button>
				)}
			</DialogActions>
		</Dialog>
	);
}
