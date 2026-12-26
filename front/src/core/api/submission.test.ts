import { expect, it } from "vite-plus/test";
import { createSubmission } from "./submission";

it("keeps the Run id across retries of the same submission only", () => {
	const submission = createSubmission();
	const request = { playbook: "playbooks/site.yml", limit: null, check: false, diff: false };
	const first = submission.identify(request);
	expect(first).toMatchObject(request);
	expect(submission.identify({ ...request }).id).toBe(first.id);

	const changed = submission.identify({ ...request, check: true });
	expect(changed.id).not.toBe(first.id);

	submission.finish();
	expect(submission.identify({ ...request, check: true }).id).not.toBe(changed.id);
});
