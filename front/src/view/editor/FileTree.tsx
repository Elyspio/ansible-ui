import { useMemo, useState } from "react";
import { Box } from "@mui/material";
import KeyboardArrowDownRoundedIcon from "@mui/icons-material/KeyboardArrowDownRounded";
import KeyboardArrowRightRoundedIcon from "@mui/icons-material/KeyboardArrowRightRounded";
import { mono } from "@/config/theme";

interface Folder {
	name: string;
	path: string;
	folders: Folder[];
	files: string[];
}

function buildTree(paths: string[]): Folder {
	const root: Folder = { name: "", path: "", folders: [], files: [] };
	for (const path of paths) {
		const segments = path.split("/");
		let folder = root;
		for (const segment of segments.slice(0, -1)) {
			const folderPath = folder.path ? `${folder.path}/${segment}` : segment;
			let next = folder.folders.find((child) => child.name === segment);
			if (!next) {
				next = { name: segment, path: folderPath, folders: [], files: [] };
				folder.folders.push(next);
			}
			folder = next;
		}
		folder.files.push(path);
	}
	const sort = (folder: Folder) => {
		folder.folders.sort((a, b) => a.name.localeCompare(b.name));
		folder.files.sort((a, b) => a.localeCompare(b));
		folder.folders.forEach(sort);
	};
	sort(root);
	return root;
}

function ancestors(path: string): string[] {
	const segments = path.split("/");
	return segments.slice(0, -1).map((_, index) => segments.slice(0, index + 1).join("/"));
}

const rowHeight = 30;

export function FileTree({
	files,
	selected,
	onSelect,
}: {
	files: string[];
	selected: string | null;
	onSelect: (path: string) => void;
}) {
	const tree = useMemo(() => buildTree(files), [files]);

	// Folders holding the selection start open; everything else starts closed.
	const [toggled, setToggled] = useState<Record<string, boolean>>({});
	const autoOpen = useMemo(() => {
		const open = new Set<string>();
		if (selected) for (const folder of ancestors(selected)) open.add(folder);
		return open;
	}, [selected]);
	const isOpen = (path: string) => toggled[path] ?? autoOpen.has(path);

	const indent = (depth: number) => `${12 + depth * 14}px`;
	const row = {
		appearance: "none",
		border: 0,
		width: "100%",
		minHeight: rowHeight,
		display: "flex",
		alignItems: "center",
		gap: 0.75,
		pr: 1.5,
		textAlign: "left",
		cursor: "pointer",
		font: "inherit",
		...mono,
		fontSize: 12.5,
		color: "text.primary",
		bgcolor: "transparent",
		"&:hover": { bgcolor: "action.hover" },
	} as const;

	const renderFolder = (folder: Folder, depth: number): React.ReactNode => (
		<>
			{folder.folders.map((child) => {
				const open = isOpen(child.path);
				return (
					<Box key={child.path}>
						<Box
							component="button"
							type="button"
							aria-expanded={open}
							onClick={() =>
								setToggled((current) => ({ ...current, [child.path]: !open }))
							}
							sx={[row, { pl: indent(depth), color: "text.secondary" }]}
						>
							{open ? (
								<KeyboardArrowDownRoundedIcon sx={{ fontSize: 16 }} />
							) : (
								<KeyboardArrowRightRoundedIcon sx={{ fontSize: 16 }} />
							)}
							{child.name}/
						</Box>
						{open && renderFolder(child, depth + 1)}
					</Box>
				);
			})}
			{folder.files.map((path) => {
				const active = path === selected;
				return (
					<Box
						key={path}
						component="button"
						type="button"
						aria-current={active ? "true" : undefined}
						title={path}
						onClick={() => onSelect(path)}
						sx={[
							row,
							{
								pl: `calc(${indent(depth)} + 22px)`,
								bgcolor: active ? "action.selected" : "transparent",
								fontWeight: active ? 650 : 400,
							},
						]}
					>
						<Box
							component="span"
							sx={{
								flex: 1,
								minWidth: 0,
								overflow: "hidden",
								textOverflow: "ellipsis",
								whiteSpace: "nowrap",
							}}
						>
							{path.split("/").pop()}
						</Box>
					</Box>
				);
			})}
		</>
	);

	return <Box sx={{ py: 0.5 }}>{renderFolder(tree, 0)}</Box>;
}
