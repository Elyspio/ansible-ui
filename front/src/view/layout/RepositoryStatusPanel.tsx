import { useState } from "react";
import { Alert, Box, Chip, CircularProgress, IconButton, Tooltip, Typography } from "@mui/material";
import KeyRoundedIcon from "@mui/icons-material/KeyRounded";
import SyncRoundedIcon from "@mui/icons-material/SyncRounded";
import { useSynchronizeRepository } from "@/core/api/mutations";
import { useRepositoryStatus } from "@/core/api/queries";
import { mono } from "@/config/theme";
import { EnrollPasskeyDialog } from "@/view/approval/EnrollPasskeyDialog";

function formatDate(value: string | null): string {
	return value ? new Date(value).toLocaleString() : "Jamais";
}

export function RepositoryStatusPanel() {
	const [enrolling, setEnrolling] = useState(false);
	const { data, dataUpdatedAt, isError } = useRepositoryStatus();
	const pulse = data?.lastHeartbeatAt;
	const stale = !pulse || dataUpdatedAt - Date.parse(pulse) > 45000;
	const synchronize = useSynchronizeRepository();
	if (!data) return null;

	return (
		<Box sx={{ px: 2, py: 1.5, borderTop: 1, borderColor: "divider" }}>
			<Tooltip title="Dernier signal reçu du service ansible-ui-runner.service · toutes les 15 s">
				<Box sx={{ mb: 1.25 }}>
					<Typography variant="caption" component="div" sx={{ fontWeight: 600 }}>
						<Box
							component="span"
							sx={{
								display: "inline-block",
								mr: 0.75,
								width: 7,
								height: 7,
								borderRadius: "50%",
								bgcolor: isError || stale ? "warning.main" : "success.main",
							}}
						/>
						Runner ·{" "}
						{isError
							? "état inconnu"
							: !pulse
								? "en attente"
								: stale
									? "sans signal"
									: "en ligne"}
					</Typography>
					<Typography
						component="div"
						sx={{ ...mono, fontSize: 11, color: "text.secondary" }}
					>
						{formatDate(pulse ?? null)}
					</Typography>
				</Box>
			</Tooltip>
			{data.isDegraded && !data.pendingRevision && (
				<Alert severity="warning" sx={{ mb: 1.25, py: 0 }}>
					<Tooltip title={data.error ?? "Synchronisation du Dépôt Ansible impossible"}>
						<Typography noWrap sx={{ maxWidth: 160, fontSize: 11.5 }}>
							Dépôt Ansible indisponible : {data.error}
						</Typography>
					</Tooltip>
				</Alert>
			)}
			<Box sx={{ display: "flex", alignItems: "center", gap: 1 }}>
				<Tooltip
					title={`Dernière sonde : ${formatDate(data.lastCheckedAt)} · Dernière synchronisation : ${formatDate(data.lastSynchronizedAt)}`}
				>
					<Chip
						size="small"
						color={data.isDegraded ? "warning" : "success"}
						variant="outlined"
						label={data.revision ? data.revision.slice(0, 8) : "Aucune révision"}
						sx={{ ...mono, fontSize: 10.5, maxWidth: 120 }}
					/>
				</Tooltip>
				<Tooltip title="Synchroniser">
					{/* A disabled button does not trigger its tooltip. */}
					<span>
						<IconButton
							size="small"
							color="primary"
							aria-label="Synchroniser"
							disabled={data.isSynchronizing || synchronize.isPending}
							onClick={() => synchronize.mutate()}
						>
							{data.isSynchronizing || synchronize.isPending ? (
								<CircularProgress size={16} />
							) : (
								<SyncRoundedIcon sx={{ fontSize: 16 }} />
							)}
						</IconButton>
					</span>
				</Tooltip>
				<Tooltip title="Créer une passkey d’approbation">
					<IconButton size="small" onClick={() => setEnrolling(true)}>
						<KeyRoundedIcon sx={{ fontSize: 16 }} />
					</IconButton>
				</Tooltip>
				<EnrollPasskeyDialog open={enrolling} onClose={() => setEnrolling(false)} />
			</Box>
			<Typography
				sx={{
					color: "text.secondary",
					mt: 0.75,
					...mono,
					fontSize: 10,
				}}
			>
				Révision distante {data.remoteRevision?.slice(0, 8) ?? "inconnue"}
				{data.isRunningPlaybook ? " · Run actif" : ""}
			</Typography>
		</Box>
	);
}
