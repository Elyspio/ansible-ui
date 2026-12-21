import { Chip } from "@mui/material";
import CallSplitRoundedIcon from "@mui/icons-material/CallSplitRounded";
import type { DraftRunSource } from "@/core/api/types";

/** Marks a Run de brouillon: unmerged code, frozen at one pushed commit. */
export function DraftRunChip({ draft }: { draft: DraftRunSource }) {
	const label = `draft ${draft.branch} @ ${draft.revision.slice(0, 8)}`;
	const sx = { color: "primary.main", borderColor: "primary.main", maxWidth: "100%" };
	return (
		<Chip
			size="small"
			variant="outlined"
			icon={<CallSplitRoundedIcon />}
			label={label}
			sx={sx}
		/>
	);
}
