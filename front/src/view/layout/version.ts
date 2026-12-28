export interface VersionInfo {
	label: string;
	href?: string;
	/** One line each, shown on hover. */
	details: string[];
}

/**
 * Reads the image tag, `<main|pr-N>-<commit>-<run id><unix seconds>`.
 * @param pullRequest Number of the pull request that brought this commit.
 * @param source Address of the repository on the forge.
 */
export function describeVersion(tag: string, pullRequest = "", source = ""): VersionInfo {
	const parts = /^(main|pr-\d+)-([0-9a-f]{12})-\d*?(\d{10})$/.exec(tag);
	if (!parts) return { label: tag, details: [] };
	const [, slot, commit, seconds] = parts;
	const built = new Date(Number(seconds) * 1000).toLocaleString("en-GB", {
		dateStyle: "medium",
		timeStyle: "short",
	});
	const page = pullRequest ? `pulls/${pullRequest}` : `commit/${commit}`;
	return {
		label: pullRequest ? `PR #${pullRequest}` : commit.slice(0, 8),
		href: source ? `${source}/${page}` : undefined,
		details: [
			slot === "main" ? "Production" : "Canary",
			`Commit ${commit}`,
			`Built ${built}`,
			tag,
		],
	};
}
