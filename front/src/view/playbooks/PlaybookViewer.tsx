import { useMemo, useState } from "react";
import {
	Alert,
	Box,
	Button,
	Dialog,
	IconButton,
	LinearProgress,
	Stack,
	Typography,
} from "@mui/material";
import FullscreenRounded from "@mui/icons-material/FullscreenRounded";
import FullscreenExitRounded from "@mui/icons-material/FullscreenExitRounded";
import ArrowBackRounded from "@mui/icons-material/ArrowBackRounded";
import { mono } from "@/config/theme";
import { usePublishedFile, usePublishedFiles } from "@/core/api/queries";
import type { PublishedFiles } from "@/core/api/types";
import { LazyCodeEditor } from "@/view/editor/LazyCodeEditor";
import { describe, display, fields, outline, reference, sections, type Fields } from "./outline";

type Navigation = { path: string; files: string[]; open: (path: string) => void };

function Parameters({ entry, omit }: { entry: Fields; omit: string[] }) {
	const values = Object.entries(entry).filter(
		([key, value]) =>
			!omit.includes(key) && !(Object.hasOwn(sections, key) && Array.isArray(value)),
	);
	if (!values.length) return null;
	return (
		<Box
			component="dl"
			sx={{
				m: 0,
				my: 1,
				px: 2,
				py: 1,
				bgcolor: "action.hover",
				borderRadius: 1,
				...mono,
				fontSize: 12.5,
			}}
		>
			{values.map(([key, value]) => (
				<Box key={key} sx={{ display: "flex", flexWrap: "wrap", columnGap: 1.5, py: 0.5 }}>
					<Box component="dt" sx={{ color: "text.secondary" }}>
						{key}
					</Box>
					<Box component="dd" sx={{ m: 0, whiteSpace: "pre-wrap", minWidth: 0 }}>
						{display(value)}
					</Box>
				</Box>
			))}
		</Box>
	);
}

function Groups({ entry, nav }: { entry: Fields; nav: Navigation }) {
	return Object.entries(sections).map(([key, title]) => {
		const items = entry[key];
		if (!Array.isArray(items) || !items.length) return null;
		return (
			<Box key={key} sx={{ mt: 2 }}>
				<Typography component="h4" sx={{ fontWeight: 650, fontSize: 14, mb: 0.75 }}>
					{title}{" "}
					<Box component="span" sx={{ color: "text.secondary", ml: 0.5 }}>
						{items.length}
					</Box>
				</Typography>
				<Steps
					entries={items.map((item) =>
						key === "roles" && typeof item === "string" ? { role: item } : fields(item),
					)}
					nav={nav}
				/>
			</Box>
		);
	});
}

function Steps({ entries, nav }: { entries: Fields[]; nav: Navigation }) {
	return (
		<Box sx={{ ml: 0.75, borderLeft: 1, borderColor: "divider" }}>
			{entries.map((entry, i) => {
				const action = describe(entry);
				const target = reference(entry, nav.path, nav.files);
				const title =
					display(entry.name) || display(entry.role) || action || "Task " + (i + 1);
				return (
					<Box
						key={i}
						component="details"
						sx={{
							pl: 2.5,
							py: 0.5,
							"&[open] > summary::before": { transform: "rotate(90deg)" },
						}}
					>
						<Box
							component="summary"
							sx={{
								listStyle: "none",
								position: "relative",
								cursor: "pointer",
								py: 0.75,
								fontSize: 14,
								fontWeight: 550,
								"&::-webkit-details-marker": { display: "none" },
								"&::before": {
									content: '"›"',
									position: "absolute",
									left: -30,
									width: 19,
									textAlign: "center",
									fontSize: 20,
									lineHeight: "20px",
									color: "text.secondary",
									bgcolor: "background.paper",
								},
								"&:hover": { color: "text.secondary" },
							}}
						>
							{title}
							{action && action !== title && (
								<Box
									sx={{
										...mono,
										fontSize: 12.5,
										color: (theme) =>
											theme.palette.mode === "dark" ? "#34d399" : "#097254",
									}}
								>
									{action}
								</Box>
							)}
							{["when", "notify"].map(
								(key) =>
									key in entry && (
										<Box
											key={key}
											sx={{
												fontSize: 12.5,
												mt: 0.25,
												color: "text.secondary",
												whiteSpace: "pre-wrap",
											}}
										>
											{key}{" "}
											<Box component="span" sx={{ ...mono }}>
												{display(entry[key])}
											</Box>
										</Box>
									),
							)}
						</Box>
						{target && (
							<Button
								size="small"
								sx={{ textTransform: "none", textAlign: "left" }}
								onClick={() => nav.open(target)}
							>
								Open {target}
							</Button>
						)}
						<Parameters entry={entry} omit={["name", "when", "notify"]} />
						<Groups entry={entry} nav={nav} />
					</Box>
				);
			})}
		</Box>
	);
}

function Content({
	source,
	nav,
	revision,
	yaml,
	full,
}: {
	source: string;
	nav: Navigation;
	revision: string;
	yaml: boolean;
	full: boolean;
}) {
	const result = useMemo(() => outline(source), [source]);
	if (yaml || !result)
		return (
			<>
				{!yaml && (
					<Alert severity="info">
						Overview unavailable for this file. Showing the original YAML.
					</Alert>
				)}
				<Box sx={{ height: full ? "calc(100dvh - 160px)" : 420, mt: 1 }}>
					<LazyCodeEditor
						key={nav.path}
						modelPath={"published/" + revision + "/" + nav.path}
						filePath={nav.path}
						value={source}
						readOnly
					/>
				</Box>
			</>
		);
	if (!result.plays) return <Steps entries={result.entries} nav={nav} />;
	return result.entries.map((entry, i) => {
		if (!("hosts" in entry)) return <Steps key={i} entries={[entry]} nav={nav} />;
		return (
			<Box key={i} component="section" sx={{ mt: 2, mb: 3 }}>
				<Typography component="h3" sx={{ fontSize: 19, fontWeight: 650 }}>
					{display(entry.name) || "Play " + (i + 1)}
				</Typography>
				<Parameters entry={entry} omit={["name"]} />
				<Groups entry={entry} nav={nav} />
			</Box>
		);
	});
}

function Reader({ root, index }: { root: string; index: PublishedFiles }) {
	const [trail, setTrail] = useState([root]);
	const [yaml, setYaml] = useState(false);
	const [full, setFull] = useState(false);
	const path = trail[trail.length - 1];
	const file = usePublishedFile(index.revision, path);
	const nav = { path, files: index.files, open: (next: string) => setTrail([...trail, next]) };
	const body = (
		<Box sx={{ overflowWrap: "anywhere", minWidth: 0 }}>
			<Stack
				direction="row"
				sx={{
					alignItems: "center",
					gap: 0.5,
					flexWrap: "wrap",
					mb: 1,
					position: "sticky",
					top: 0,
					zIndex: 1,
					bgcolor: "background.paper",
					py: 0.5,
				}}
			>
				{trail.length > 1 && (
					<IconButton
						aria-label="Back to previous file"
						onClick={() => setTrail(trail.slice(0, -1))}
					>
						<ArrowBackRounded />
					</IconButton>
				)}
				{(full || trail.length > 1) && (
					<Typography
						sx={{ ...mono, fontSize: 12, color: "text.secondary", flex: "1 1 200px" }}
					>
						{path}
					</Typography>
				)}
				<Box sx={{ display: "flex", alignItems: "center", gap: 0.5 }}>
					{["Overview", "YAML"].map((label, i) => (
						<Button
							key={label}
							size="small"
							aria-pressed={yaml === Boolean(i)}
							color="inherit"
							sx={{
								bgcolor: yaml === Boolean(i) ? "action.selected" : undefined,
								color: yaml === Boolean(i) ? "text.primary" : "text.secondary",
								fontWeight: yaml === Boolean(i) ? 700 : 450,
							}}
							onClick={() => setYaml(Boolean(i))}
						>
							{label}
						</Button>
					))}
					<IconButton
						aria-label={full ? "Exit fullscreen" : "View fullscreen"}
						onClick={() => setFull(!full)}
					>
						{full ? <FullscreenExitRounded /> : <FullscreenRounded />}
					</IconButton>
				</Box>
			</Stack>
			{file.isPending ? (
				<LinearProgress />
			) : file.isError ? (
				<Alert
					severity="error"
					action={
						<Button color="inherit" onClick={() => void file.refetch()}>
							Retry
						</Button>
					}
				>
					Could not load this file.
				</Alert>
			) : file.data.isVault || file.data.content === null ? (
				<Alert severity="info">
					{file.data.isVault
						? "Encrypted Vault file."
						: file.data.isTooLarge
							? "File too large to display."
							: "File cannot be displayed."}
				</Alert>
			) : (
				<Content
					key={path}
					source={file.data.content}
					nav={nav}
					revision={index.revision}
					yaml={yaml}
					full={full}
				/>
			)}
		</Box>
	);
	return full ? (
		<Dialog open fullScreen aria-label="Playbook viewer" onClose={() => setFull(false)}>
			<Box sx={{ p: { xs: 2, md: 4 }, width: "100%", maxWidth: 1100, mx: "auto" }}>
				{body}
			</Box>
		</Dialog>
	) : (
		body
	);
}

export function PlaybookViewer({ path }: { path: string }) {
	const index = usePublishedFiles();
	if (index.isPending) return <LinearProgress />;
	if (index.isError)
		return (
			<Alert
				severity="error"
				action={
					<Button color="inherit" onClick={() => void index.refetch()}>
						Retry
					</Button>
				}
			>
				Could not load published files.
			</Alert>
		);
	return <Reader key={path + ":" + index.data.revision} root={path} index={index.data} />;
}
