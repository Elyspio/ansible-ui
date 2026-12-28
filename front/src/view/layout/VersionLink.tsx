import { Box, Link, Tooltip, Typography } from "@mui/material";
import { appPullRequest, appSourceUrl, appVersion } from "@/config/runtime";
import { mono } from "@/config/theme";
import { describeVersion } from "./version";

const { label, href, details } = describeVersion(appVersion, appPullRequest, appSourceUrl);

export function VersionLink() {
	return (
		<Tooltip
			title={
				details.length > 0 &&
				details.map((line) => (
					<Box key={line} sx={{ overflowWrap: "anywhere" }}>
						{line}
					</Box>
				))
			}
		>
			<Typography
				noWrap
				component="span"
				sx={{ color: "text.secondary", ...mono, fontSize: 10.5 }}
			>
				{href ? (
					<Link href={href} target="_blank" rel="noreferrer" color="inherit">
						{label}
					</Link>
				) : (
					label
				)}
			</Typography>
		</Tooltip>
	);
}
