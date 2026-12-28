import { useState } from "react";
import {
	Alert,
	Box,
	Button,
	Dialog,
	DialogActions,
	DialogContent,
	DialogTitle,
	MenuItem,
	TextField,
	Typography,
} from "@mui/material";
import KeyRoundedIcon from "@mui/icons-material/KeyRounded";
import { useSnackbar } from "notistack";
import { mono } from "@/config/theme";
import { errorMessage } from "@/core/api/mutations";
import {
	useChangeSchedule,
	type ScheduleChange,
	type ScheduleEditing,
	type ScheduleProfile,
	type Schedules,
} from "@/core/api/schedules";
import {
	describeCadence,
	firstSlot,
	INTERVALS,
	intervalLabel,
	isWeekly,
	toCadence,
	toForm,
	WEEKDAYS,
} from "./cadence";

const VERBS = { create: "created", update: "updated", delete: "deleted" } as const;
const ID = /^[a-z0-9][a-z0-9_-]{0,63}$/;
const utc = new Intl.DateTimeFormat("en-GB", {
	weekday: "short",
	day: "numeric",
	month: "short",
	hour: "2-digit",
	minute: "2-digit",
	timeZone: "UTC",
});
const local = new Intl.DateTimeFormat("en-GB", { hour: "2-digit", minute: "2-digit" });

/** The dialog keeps the schedules it was opened with: only what the operator read can be signed. */
function useSignedChange(current: Schedules, onClose: () => void) {
	const [seen] = useState(current);
	const { enqueueSnackbar } = useSnackbar();
	const change = useChangeSchedule({
		onSuccess: ({ id, action }) => {
			enqueueSnackbar(`Schedule ${id} ${VERBS[action]}`, { variant: "success" });
			onClose();
		},
		onError: (error) =>
			enqueueSnackbar(`Schedule not changed: ${errorMessage(error)}`, { variant: "error" }),
	});
	const stale = !change.isPending && seen.version !== current.version;
	return {
		seen,
		stale,
		isPending: change.isPending,
		submit: (value: ScheduleChange) => change.mutate({ change: value, seen }),
	};
}

function Notices({ stale, isPending }: { stale: boolean; isPending: boolean }) {
	return (
		<>
			{stale && (
				<Alert severity="warning">
					The schedules changed. Close this window and open it again.
				</Alert>
			)}
			{isPending && (
				<Alert severity="info">
					Sign with your passkey. The Rebond then applies the change, after the current
					run if there is one.
				</Alert>
			)}
		</>
	);
}

export function ScheduleDialog({
	current,
	profile,
	onClose,
}: {
	current: Schedules & { editing: ScheduleEditing };
	/** Schedule to edit. Undefined to create one. */
	profile?: ScheduleProfile;
	onClose: () => void;
}) {
	const { seen, stale, isPending, submit } = useSignedChange(current, onClose);
	const { playbooks, limits } = current.editing;
	const [id, setId] = useState(profile?.id ?? "");
	const [playbook, setPlaybook] = useState(profile?.playbook ?? "");
	const [limit, setLimit] = useState<string | undefined>(
		profile ? (profile.limit ?? "") : limits.length === 1 ? limits[0] : undefined,
	);
	const [cadence, setCadence] = useState(() =>
		toForm(profile ?? { everyHours: 24, offsetMinutes: 120 }),
	);
	const [timeout, setTimeoutMinutes] = useState(String(profile?.timeoutMinutes ?? 20));

	const taken = !profile && seen.schedules.some((s) => s.profile.id === id);
	const badId = id !== "" && !ID.test(id);
	const slots = toCadence(cadence);
	const minutes = Number(timeout);
	const badTimeout = !Number.isInteger(minutes) || minutes < 1 || minutes > 1440;
	const ready =
		ID.test(id) &&
		!taken &&
		playbooks.includes(playbook) &&
		limit !== undefined &&
		limits.includes(limit) &&
		slots !== null &&
		!badTimeout;
	const intervals = INTERVALS.includes(cadence.everyHours)
		? INTERVALS
		: [...INTERVALS, cadence.everyHours];
	const first = slots && firstSlot(slots, Date.now());

	const save = () => {
		if (!ready || !slots) return;
		submit({
			action: profile ? "update" : "create",
			id,
			profile: {
				id,
				playbook,
				limit: limit || null,
				...slots,
				timeoutMinutes: minutes,
			},
		});
	};

	return (
		<Dialog open onClose={onClose} fullWidth maxWidth="sm">
			<DialogTitle>{profile ? `Edit ${profile.id}` : "New schedule"}</DialogTitle>
			<DialogContent sx={{ display: "grid", gap: 2.5, pt: "8px !important" }}>
				<Notices stale={stale} isPending={isPending} />
				{!profile && (
					<TextField
						label="Name"
						value={id}
						onChange={(e) => setId(e.target.value)}
						error={badId || taken}
						helperText={
							taken
								? "This name already exists."
								: "Lowercase letters, digits, - and _. It cannot be changed later."
						}
						autoFocus
						required
					/>
				)}
				<TextField
					select
					label="Playbook"
					value={playbooks.includes(playbook) ? playbook : ""}
					onChange={(e) => setPlaybook(e.target.value)}
					helperText="Playbooks allowed on the Rebond."
					required
				>
					{playbooks.map((path) => (
						<MenuItem key={path} value={path} sx={mono}>
							{path}
						</MenuItem>
					))}
				</TextField>
				<TextField
					select
					label="Target"
					value={limit !== undefined && limits.includes(limit) ? limit : ""}
					onChange={(e) => setLimit(e.target.value)}
					slotProps={{
						select: {
							displayEmpty: limit === "",
							renderValue: (value) => (value as string) || "Whole inventory",
						},
						inputLabel: { shrink: limit !== undefined },
					}}
					helperText="Targets allowed on the Rebond."
					required
				>
					{limits.map((target) => (
						<MenuItem key={target} value={target}>
							{target || "Whole inventory"}
						</MenuItem>
					))}
				</TextField>
				<Box
					sx={{
						display: "grid",
						gap: 2,
						gridTemplateColumns: { xs: "1fr", sm: "repeat(3, minmax(0,1fr))" },
					}}
				>
					<TextField
						select
						label="Repeat"
						value={cadence.everyHours}
						onChange={(e) =>
							setCadence({ ...cadence, everyHours: Number(e.target.value) })
						}
					>
						{intervals.map((hours) => (
							<MenuItem key={hours} value={hours}>
								{intervalLabel(hours)}
							</MenuItem>
						))}
					</TextField>
					{isWeekly(cadence.everyHours) && (
						<TextField
							select
							label="Day"
							value={cadence.weekday}
							onChange={(e) =>
								setCadence({ ...cadence, weekday: Number(e.target.value) })
							}
						>
							{WEEKDAYS.map((day, index) => (
								<MenuItem key={day} value={index}>
									{day}
								</MenuItem>
							))}
						</TextField>
					)}
					{INTERVALS.includes(cadence.everyHours) && (
						<TextField
							type="time"
							label={cadence.everyHours < 24 ? "One run at (UTC)" : "Time (UTC)"}
							value={cadence.time}
							onChange={(e) => setCadence({ ...cadence, time: e.target.value })}
							error={!slots}
							slotProps={{ inputLabel: { shrink: true } }}
						/>
					)}
				</Box>
				<TextField
					type="number"
					label="Timeout (minutes)"
					value={timeout}
					onChange={(e) => setTimeoutMinutes(e.target.value)}
					error={badTimeout}
					helperText="1 to 1440. The run is stopped after this delay."
				/>
				<Box sx={{ borderTop: 1, borderColor: "divider", pt: 2 }}>
					{slots && first && (
						<Typography variant="body2">
							{describeCadence(slots)} UTC.{" "}
							{first.open
								? `The slot of ${utc.format(first.at)} UTC is still open: the first run starts as soon as the change is applied.`
								: `First run ${utc.format(first.at)} UTC, ${local.format(first.at)} on this device.`}
						</Typography>
					)}
					<Typography variant="body2" color="text.secondary" sx={{ mt: 0.5 }}>
						Every run uses the revision approved at that time, without a new signature.
					</Typography>
				</Box>
			</DialogContent>
			<DialogActions sx={{ px: 3, pb: 2.5 }}>
				<Button color="inherit" onClick={onClose}>
					Close
				</Button>
				<Button
					variant="contained"
					startIcon={<KeyRoundedIcon />}
					disabled={!ready || stale}
					loading={isPending}
					onClick={save}
				>
					{profile ? "Sign and save" : "Sign and create"}
				</Button>
			</DialogActions>
		</Dialog>
	);
}

export function DeleteScheduleDialog({
	current,
	profile,
	onClose,
}: {
	current: Schedules;
	profile: ScheduleProfile;
	onClose: () => void;
}) {
	const { stale, isPending, submit } = useSignedChange(current, onClose);
	return (
		<Dialog open onClose={onClose} fullWidth maxWidth="xs">
			<DialogTitle>Delete {profile.id}?</DialogTitle>
			<DialogContent sx={{ display: "grid", gap: 2 }}>
				<Notices stale={stale} isPending={isPending} />
				<Typography sx={{ overflowWrap: "anywhere" }}>
					<Box component="code">{profile.playbook}</Box> on{" "}
					{profile.limit || "the whole inventory"} will no longer run by itself. A queued
					run is refused, a running one continues. Past runs stay in the history.
				</Typography>
			</DialogContent>
			<DialogActions sx={{ px: 3, pb: 2.5 }}>
				<Button color="inherit" onClick={onClose}>
					Close
				</Button>
				<Button
					variant="contained"
					color="error"
					startIcon={<KeyRoundedIcon />}
					disabled={stale}
					loading={isPending}
					onClick={() => submit({ action: "delete", id: profile.id, profile: null })}
				>
					Sign and delete
				</Button>
			</DialogActions>
		</Dialog>
	);
}
