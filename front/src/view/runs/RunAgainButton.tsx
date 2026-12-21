import { useNavigate } from "react-router";
import { Button, Tooltip } from "@mui/material";
import ReplayRoundedIcon from "@mui/icons-material/ReplayRounded";
import { useSnackbar } from "notistack";
import { errorMessage, useRepeatRun } from "@/core/api/mutations";
import type { Run } from "@/core/api/types";

export function RunAgainButton({ run }: { run: Run }) {
	const navigate = useNavigate();
	const { enqueueSnackbar } = useSnackbar();
	const repeat = useRepeatRun();
	if (run.draft) return null;
	return (
		<Tooltip title="Same settings, using the current published revision">
			<span>
				<Button
					size="small"
					variant="outlined"
					startIcon={<ReplayRoundedIcon />}
					disabled={repeat.isPending}
					loading={repeat.isPending}
					onClick={() => {
						if (repeat.isPending) return;
						repeat.mutate(run.id, {
							onSuccess: (created) => void navigate(`/runs/${created.id}`),
							onError: (error) =>
								enqueueSnackbar(`Could not run again: ${errorMessage(error)}`, {
									variant: "error",
								}),
						});
					}}
				>
					Run again
				</Button>
			</span>
		</Tooltip>
	);
}
