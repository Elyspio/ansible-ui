import { useMemo, useState } from "react";
import { Box, Button, ListItemButton, Typography } from "@mui/material";
import { mono, terminal } from "@/config/theme";
import type { HostRecap, Run } from "@/core/api/types";
import { AnsiText } from "./AnsiText";
import {
	parseOutput,
	sharedDomain,
	summarize,
	withRescues,
	type HostOutcome,
	type HostSummary,
	type Step,
	type StepStatus,
} from "./output";
import { Terminal } from "./Terminal";

const statusColors: Record<StepStatus, string> = {
	ok: "success.main",
	changed: "warning.main",
	skipped: "text.secondary",
	failed: "error.main",
	unreachable: "error.main",
	ignored: "warning.main",
	rescued: "warning.main",
};

const outcomeColors: Record<HostOutcome, string> = {
	failed: "error.main",
	unreachable: "error.main",
	changed: "warning.main",
	unchanged: "success.main",
};

/** Output of a Run. The hosts, worst first, reduce it to their own tasks. */
export function RunOutput({ run }: { run: Run }) {
	const active = run.status === "Queued" || run.status === "Running";
	const text = useMemo(() => (run.output ?? []).join(""), [run.output]);
	const steps = useMemo(() => parseOutput(text), [text]);
	const hosts = useMemo(() => summarize(run.recap, steps), [run.recap, steps]);
	const domain = useMemo(() => sharedDomain(hosts.map(({ host }) => host)), [hosts]);
	// Undefined until the operator chooses: a finished Run then opens on its first problem.
	const [choice, setChoice] = useState<string | null>();

	if (hosts.length === 0) return <Terminal text={text} follow={active} />;

	const problem = hosts.find(
		({ outcome }) => outcome === "failed" || outcome === "unreachable",
	)?.host;
	const selected = choice === undefined ? (active ? null : (problem ?? null)) : choice;
	const recap = run.recap.find(({ host }) => host === selected);

	return (
		<Box
			sx={{
				flex: 1,
				minHeight: { xs: 560, md: 320 },
				display: "grid",
				gridTemplateColumns: { xs: "minmax(0, 1fr)", md: "auto minmax(0, 1fr)" },
				gridTemplateRows: { xs: "200px minmax(0, 1fr)", md: "minmax(0, 1fr)" },
				border: 1,
				borderColor: "divider",
				borderRadius: 2,
				overflow: "hidden",
			}}
		>
			<HostList hosts={hosts} domain={domain} selected={selected} onSelect={setChoice} />
			<Box sx={{ display: "flex", flexDirection: "column", minWidth: 0, minHeight: 0 }}>
				{selected === null ? (
					<Terminal text={text} follow={active} embedded />
				) : (
					<HostSteps
						key={selected}
						host={selected}
						recap={recap}
						steps={withRescues(steps.get(selected) ?? [], recap)}
						onShowAll={() => setChoice(null)}
					/>
				)}
			</Box>
		</Box>
	);
}

function HostList({
	hosts,
	domain,
	selected,
	onSelect,
}: {
	hosts: HostSummary[];
	domain: string;
	selected: string | null;
	onSelect: (host: string | null) => void;
}) {
	const row = (host: string | null, label: string, count: number, color: string) => (
		<ListItemButton
			key={host}
			component="button"
			selected={selected === host}
			aria-pressed={selected === host}
			title={host ?? undefined}
			onClick={() => onSelect(host)}
			sx={{
				...mono,
				width: "100%",
				justifyContent: "space-between",
				gap: 2,
				px: 1.25,
				py: 0.5,
				borderRadius: "5px",
				fontSize: 12.5,
				lineHeight: 1.5,
				textAlign: "left",
				"&.Mui-selected, &.Mui-selected:hover": {
					bgcolor: "background.raised",
					boxShadow: (theme) => `inset 2px 0 ${theme.palette.primary.main}`,
				},
			}}
		>
			<Box component="span" sx={{ overflowWrap: "anywhere" }}>
				{label}
			</Box>
			{count > 0 && (
				<Box component="span" sx={{ color }}>
					{count}
				</Box>
			)}
		</ListItemButton>
	);

	return (
		<Box
			component="nav"
			aria-label="Hosts"
			sx={{
				overflow: "auto",
				p: 0.75,
				minWidth: { md: 232 },
				maxWidth: { md: 340 },
				borderRight: { md: 1 },
				borderBottom: { xs: 1, md: 0 },
				// Per breakpoint too: the responsive shorthands above reset the color.
				borderColor: { xs: "divider", md: "divider" },
			}}
		>
			{row(null, "All hosts", hosts.length, "text.secondary")}
			{(["failed", "unreachable", "changed", "unchanged"] as const).map((outcome) => {
				const group = hosts.filter((host) => host.outcome === outcome);
				if (group.length === 0) return null;
				return (
					<Box key={outcome} role="group" aria-label={`${group.length} ${outcome}`}>
						<Typography
							sx={{
								px: 1.25,
								pt: 1.5,
								pb: 0.375,
								fontSize: 12,
								fontWeight: 620,
								color: outcomeColors[outcome],
							}}
						>
							{group.length} {outcome}
						</Typography>
						{group.map(({ host, changed }) =>
							row(
								host,
								domain ? host.slice(0, -domain.length) : host,
								outcome === "changed" ? changed : 0,
								"warning.main",
							),
						)}
					</Box>
				);
			})}
		</Box>
	);
}

function HostSteps({
	host,
	recap,
	steps,
	onShowAll,
}: {
	host: string;
	recap: HostRecap | undefined;
	steps: Step[];
	onShowAll: () => void;
}) {
	const severalPlays = steps.some((step) => step.play !== steps[0].play);
	const counts = recap
		? (["failed", "unreachable", "changed", "ok", "skipped"] as const).filter(
				(status) => recap[status] > 0,
			)
		: [];

	return (
		<>
			<Box sx={{ px: 2, py: 1.5, borderBottom: 1, borderColor: "divider" }}>
				<Typography variant="h5" component="h2" sx={{ ...mono, overflowWrap: "anywhere" }}>
					{host}
				</Typography>
				{counts.length > 0 && (
					<Box sx={{ display: "flex", flexWrap: "wrap", columnGap: 1.5, fontSize: 13 }}>
						{counts.map((status) => (
							<Box
								key={status}
								component="span"
								sx={{
									color:
										status === "ok" ? "text.secondary" : statusColors[status],
								}}
							>
								{recap?.[status]} {status}
							</Box>
						))}
					</Box>
				)}
			</Box>
			<Box
				tabIndex={0}
				role="region"
				aria-label={`Tasks of ${host}`}
				sx={{ flex: 1, overflow: "auto", px: 2, py: 1 }}
			>
				{steps.length === 0 && (
					<Box sx={{ py: 1 }}>
						<Typography variant="body2" sx={{ color: "text.secondary", mb: 1 }}>
							The output has no task line for this host.
						</Typography>
						<Button size="small" variant="outlined" onClick={onShowAll}>
							Show complete output
						</Button>
					</Box>
				)}
				{steps.map((step, index) => (
					// Steps are append-only: their position identifies them.
					<Box key={index}>
						{severalPlays && step.play !== steps[index - 1]?.play && (
							<Typography
								component="h3"
								sx={{
									fontSize: 13,
									fontWeight: 620,
									pt: index > 0 ? 2 : 0.5,
									pb: 0.5,
								}}
							>
								{step.play}
							</Typography>
						)}
						<StepRow step={step} />
					</Box>
				))}
			</Box>
		</>
	);
}

function StepRow({ step }: { step: Step }) {
	return (
		<Box
			sx={{
				display: "grid",
				gridTemplateColumns: "88px minmax(0, 1fr)",
				columnGap: 1,
				py: 0.5,
				fontSize: 13,
				color: step.status === "skipped" ? "text.secondary" : "text.primary",
			}}
		>
			<Box component="span" sx={{ color: statusColors[step.status] }}>
				{step.status}
			</Box>
			<Box component="span" sx={{ overflowWrap: "anywhere" }}>
				{step.task}
			</Box>
			{step.items.map((item, index) => (
				<Box
					key={index}
					sx={{ ...mono, gridColumn: 2, fontSize: 12.5, overflowWrap: "anywhere" }}
				>
					<Box component="span" sx={{ color: statusColors[item.status] }}>
						{item.status}
					</Box>{" "}
					{item.label}
				</Box>
			))}
			{step.details.map((detail, index) => (
				<Box
					key={index}
					component="pre"
					sx={{
						...mono,
						gridColumn: 2,
						mt: 0.5,
						mb: 0.75,
						px: 1.5,
						py: 1,
						maxHeight: 360,
						overflow: "auto",
						bgcolor: terminal.background,
						color:
							step.status === "failed" || step.status === "unreachable"
								? terminal.error
								: terminal.text,
						border: `1px solid ${terminal.border}`,
						borderRadius: "6px",
						fontSize: 12.5,
						lineHeight: 1.6,
						whiteSpace: "pre-wrap",
						overflowWrap: "anywhere",
						colorScheme: "dark",
					}}
				>
					<AnsiText text={detail} />
				</Box>
			))}
		</Box>
	);
}
