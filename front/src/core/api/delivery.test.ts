import { expect, it, vi } from "vite-plus/test";
import { describeDelivery } from "./delivery";

vi.mock("@/core/api/client", () => ({ http: {} }));

const main = "main-05330aff964f-1";
const pr4 = "pr-4-bc53d77d459d-1";

it("stays silent in ordinary production and in development", () => {
	expect(describeDelivery(main)).toBeNull();
	expect(describeDelivery(main, { canaryRequested: false, version: main })).toBeNull();
	expect(describeDelivery("dev", { canaryRequested: true, version: null })).toBeNull();
	// Two releases of production coexist during a rollout.
	expect(
		describeDelivery(main, { canaryRequested: false, version: "main-aaaaaaaaaaaa-2" }),
	).toBeNull();
});

it("says that production answers when no Canary is deployed", () => {
	const notice = describeDelivery(main, { canaryRequested: true, version: main });
	expect(notice?.severity).toBe("warning");
	expect(notice?.text).toContain("this is production");
	expect(notice?.text).toContain(main);
});

it("names the pull request served by Canary, even before the API answers", () => {
	for (const delivery of [undefined, { canaryRequested: true, version: pr4 }])
		expect(describeDelivery(pr4, delivery)?.text).toContain("Canary of PR #4");
});

it("asks to reload when the page and the API come from different slots", () => {
	const versions = [
		[pr4, main],
		[main, pr4],
		[pr4, "pr-5-aaaaaaaaaaaa-1"],
	];
	for (const [page, version] of versions)
		expect(describeDelivery(page, { canaryRequested: true, version })?.reload).toBe(true);
});
