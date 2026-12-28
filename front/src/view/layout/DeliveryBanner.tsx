import { Alert, Button } from "@mui/material";
import { useDeliveryNotice } from "@/core/api/delivery";

/** Shown on every page as soon as Canary is involved. Never in ordinary production. */
export function DeliveryBanner() {
	const notice = useDeliveryNotice();
	if (!notice) return null;
	return (
		<Alert
			severity={notice.severity}
			sx={{ borderRadius: 0, overflowWrap: "anywhere" }}
			action={
				notice.reload && (
					<Button color="inherit" size="small" onClick={() => window.location.reload()}>
						Reload
					</Button>
				)
			}
		>
			{notice.text}
		</Alert>
	);
}
