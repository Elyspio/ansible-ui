import { Box } from "@mui/material";
import { terminal } from "@/config/theme";

/** Control and direction characters can make a line read differently from what Ansible executes. */
export function revealInvisible(text: string): string {
	return text.replace(
		/[^\P{C}\t]|[\u2028\u2029]/gu,
		(character) =>
			`<U+${character.codePointAt(0)?.toString(16).toUpperCase().padStart(4, "0")}>`,
	);
}

function lineColor(line: string): string | undefined {
	if (line.startsWith("diff --git ")) return "#8fb8d8";
	if (line.startsWith("@@")) return terminal.muted;
	if (line.startsWith("+")) return "#7fc58f";
	if (line.startsWith("-")) return "#e58a7a";
	return undefined;
}

export function DiffView({ diff }: { diff: string }) {
	if (!diff) return null;
	return (
		<Box
			component="pre"
			sx={{
				m: 0,
				p: 2,
				maxHeight: "50dvh",
				overflow: "auto",
				borderRadius: 1,
				bgcolor: terminal.background,
				color: terminal.text,
				fontSize: 12,
			}}
		>
			{diff.split("\n").map((line, index) => (
				<Box key={index} component="span" sx={{ display: "block" }}>
					<span style={{ color: lineColor(line) }}>{revealInvisible(line) || " "}</span>
				</Box>
			))}
		</Box>
	);
}
