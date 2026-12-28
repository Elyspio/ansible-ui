import { useState } from "react";
import { Link as RouterLink } from "react-router";
import { Alert, Box, Button, IconButton, Link, Skeleton, Tooltip, Typography } from "@mui/material";
import AddRoundedIcon from "@mui/icons-material/AddRounded";
import DeleteOutlineRoundedIcon from "@mui/icons-material/DeleteOutlineRounded";
import EditRoundedIcon from "@mui/icons-material/EditRounded";
import ScheduleRoundedIcon from "@mui/icons-material/ScheduleRounded";
import { mono } from "@/config/theme";
import {
	usePauseSchedule,
	useSchedules,
	type Schedule,
	type ScheduleProfile,
} from "@/core/api/schedules";
import { LaunchDialog } from "@/view/playbooks/LaunchDialog";
import { EmptyState } from "@/view/components/EmptyState";
import { describeCadence } from "./cadence";
import { DeleteScheduleDialog, ScheduleDialog } from "./ScheduleDialogs";

const stamp = new Intl.DateTimeFormat("en-GB", {
	day: "numeric",
	month: "short",
	hour: "2-digit",
	minute: "2-digit",
	timeZone: "UTC",
});
const marks = {
	Succeeded: ["✓", "success.main"],
	Failed: ["×", "error.main"],
	Running: ["▶", "primary.main"],
	Interrupted: ["!", "warning.main"],
	Canceled: ["−", "text.secondary"],
	Queued: ["…", "text.secondary"],
} as const;

export function ScheduleRow({
	schedule: s,
	onEdit,
	onDelete,
}: {
	schedule: Schedule;
	/** Absent when the Rebond accepts no change. */
	onEdit?: () => void;
	onDelete?: () => void;
}) {
	const p = s.profile;
	const pause = usePauseSchedule(p.id);
	const [launch, setLaunch] = useState(false);
	const last = s.history[0];
	return (
		<Box
			component="article"
			aria-label={p.id}
			sx={{ borderTop: 1, borderColor: "divider", py: 2.5, display: "grid", gap: 1.5 }}
		>
			<Box
				sx={{
					display: "grid",
					gridTemplateColumns: {
						xs: "minmax(0,1fr)",
						sm: "minmax(0,1fr) auto",
						lg: "minmax(0,1fr) 302px 175px auto",
					},
					alignItems: "center",
					gap: 2,
				}}
			>
				<Box sx={{ overflowWrap: "anywhere" }}>
					<Typography component="h2" variant="h4">
						{p.id}
					</Typography>
					<Typography sx={{ ...mono, fontSize: 13, my: 0.5 }}>{p.playbook}</Typography>
					<Typography variant="body2" color="text.secondary">
						Target {p.limit || "all hosts"}, timeout {p.timeoutMinutes} min
					</Typography>
				</Box>
				<Box>
					{last ? (
						<>
							<Link
								component={RouterLink}
								to={"/runs/" + last.id}
								color="inherit"
								variant="body2"
							>
								{last.status} at {stamp.format(new Date(last.createdAt))}
							</Link>
							<Box sx={{ display: "flex", flexWrap: "wrap", mt: 0.5 }}>
								{[...s.history].reverse().map((run) => {
									const [mark, color] = marks[run.status];
									const label =
										run.status +
										" " +
										stamp.format(new Date(run.createdAt)) +
										" UTC";
									return (
										<Tooltip key={run.id} title={label}>
											<IconButton
												component={RouterLink}
												to={"/runs/" + run.id}
												aria-label={label}
												sx={{
													width: 24,
													height: 32,
													borderRadius: 1,
													color,
													fontSize: 17,
													fontWeight: 700,
													borderBottom: 3,
													borderColor: "currentColor",
												}}
											>
												{mark}
											</IconButton>
										</Tooltip>
									);
								})}
							</Box>
						</>
					) : (
						<Typography color="text.secondary">No scheduled runs yet</Typography>
					)}
				</Box>
				<Box>
					<Typography variant="body2" color="text.secondary">
						{describeCadence(p)}
					</Typography>
					<Typography sx={{ fontWeight: 620, fontVariantNumeric: "tabular-nums" }}>
						{s.paused
							? "Paused"
							: s.blocked
								? "Blocked"
								: "Next " + stamp.format(new Date(s.next))}
					</Typography>
				</Box>
				<Box sx={{ display: "flex", flexWrap: "wrap", alignItems: "center", gap: 1 }}>
					<Button
						variant="outlined"
						disabled={pause.isPending}
						onClick={() => pause.mutate(!s.paused)}
					>
						{s.paused ? "Resume" : "Pause"}
					</Button>
					<Button disabled={!!s.blocked} onClick={() => setLaunch(true)}>
						Run now
					</Button>
					{onEdit && (
						<Tooltip title="Edit">
							<IconButton aria-label={"Edit " + p.id} onClick={onEdit}>
								<EditRoundedIcon fontSize="small" />
							</IconButton>
						</Tooltip>
					)}
					{onDelete && (
						<Tooltip title="Delete">
							<IconButton aria-label={"Delete " + p.id} onClick={onDelete}>
								<DeleteOutlineRoundedIcon fontSize="small" />
							</IconButton>
						</Tooltip>
					)}
				</Box>
			</Box>
			{pause.error && (
				<Alert severity="error">Could not change schedule. Refresh and retry.</Alert>
			)}
			{s.blocked && <Alert severity="warning">{s.blocked}</Alert>}
			{s.overdue && (
				<Alert severity="warning">
					No successful run on this revision in the last {p.everyHours * 2} hours.
				</Alert>
			)}
			{s.skippedAt && (
				<Typography variant="body2" color="text.secondary">
					Last skipped at {stamp.format(new Date(s.skippedAt))} UTC ({s.reason})
				</Typography>
			)}
			{launch && (
				<LaunchDialog
					playbook={{ path: p.playbook }}
					initialOptions={{ limit: p.limit ? [p.limit] : [], check: false, diff: false }}
					onClose={() => setLaunch(false)}
				/>
			)}
		</Box>
	);
}

export function SchedulesPage() {
	const { data, isPending, error } = useSchedules();
	const [creating, setCreating] = useState(false);
	const [editing, setEditing] = useState<ScheduleProfile | null>(null);
	const [deleting, setDeleting] = useState<ScheduleProfile | null>(null);
	const rules = data?.editing;
	const create = rules && (
		<Button
			variant="contained"
			startIcon={<AddRoundedIcon />}
			onClick={() => setCreating(true)}
		>
			New schedule
		</Button>
	);
	return (
		<Box sx={{ px: { xs: 2, md: 5 }, py: 4, maxWidth: 1350 }}>
			<Box
				sx={{
					display: "flex",
					flexWrap: "wrap",
					justifyContent: "space-between",
					gap: 1.5,
				}}
			>
				<Typography variant="h1">Schedules</Typography>
				{!!data?.schedules.length && create}
			</Box>
			<Typography color="text.secondary" sx={{ mt: 0.5, mb: 3, maxWidth: "76ch" }}>
				Times in UTC. Select a run to inspect its log. Pausing skips future slots and leaves
				queued and running jobs alone. Every other change needs your passkey.
			</Typography>
			{isPending && <Skeleton height={100} />}
			{error && (
				<Alert severity="error">
					Could not load schedules. Check that the Rebond has published its profiles.
				</Alert>
			)}
			{data && !rules && (
				<Alert severity="info" sx={{ mb: 3 }}>
					{data.version === 0
						? "The Rebond has not reported its schedules yet. Check that its worker is up to date."
						: "Read-only. Enrol a passkey on the Rebond to change schedules here."}
				</Alert>
			)}
			{data?.schedules.length === 0 && (
				<EmptyState
					icon={<ScheduleRoundedIcon />}
					title="No schedules"
					hint="A schedule runs an allowed playbook by itself, on the approved revision."
					action={create}
				/>
			)}
			{data?.schedules.map((s) => (
				<ScheduleRow
					key={s.profile.id}
					schedule={s}
					onEdit={rules ? () => setEditing(s.profile) : undefined}
					onDelete={rules ? () => setDeleting(s.profile) : undefined}
				/>
			))}
			{rules && (creating || editing) && (
				<ScheduleDialog
					current={{ ...data, editing: rules }}
					profile={editing ?? undefined}
					onClose={() => {
						setCreating(false);
						setEditing(null);
					}}
				/>
			)}
			{rules && deleting && (
				<DeleteScheduleDialog
					current={data}
					profile={deleting}
					onClose={() => setDeleting(null)}
				/>
			)}
		</Box>
	);
}
