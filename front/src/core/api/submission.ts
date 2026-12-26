/**
 * Gives a submission the same Run id for as long as the operator retries it: when an API replica dies
 * after queuing the Run, the retry gets that Run back instead of executing the playbook twice.
 * Other settings, or `finish`, make a new intent.
 */
export function createSubmission() {
	let current: { content: string; id: string } | null = null;
	return {
		identify<T extends object>(request: T): T & { id: string } {
			const content = JSON.stringify(request);
			if (current?.content !== content) current = { content, id: crypto.randomUUID() };
			return { ...request, id: current.id };
		},
		finish(): void {
			current = null;
		},
	};
}
