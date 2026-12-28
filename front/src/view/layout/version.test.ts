import { expect, it } from "vite-plus/test";
import { describeVersion } from "./version";

const source = "https://forge.example.org/owner/app";

it("links to the pull request and keeps the details for the tooltip", () => {
	const main = describeVersion("main-05330aff964f-5961798423670", "4", source);
	expect(main.label).toBe("PR #4");
	expect(main.href).toBe(source + "/pulls/4");
	expect(main.details[0]).toBe("Production");
	expect(main.details[1]).toBe("Commit 05330aff964f");
	expect(main.details[2]).toContain("Dec 2026");
	expect(main.details[3]).toBe("main-05330aff964f-5961798423670");
	expect(describeVersion("pr-8-6d01da9578e2-5971798473069", "8", source).details[0]).toBe(
		"Canary",
	);
});

it("links to the commit when no pull request brought it", () => {
	const version = describeVersion("main-05330aff964f-5961798423670", "", source);
	expect(version).toMatchObject({ label: "05330aff", href: source + "/commit/05330aff964f" });
});

it("shows any other version as it is, without a link", () => {
	expect(describeVersion("dev", "", source)).toEqual({ label: "dev", details: [] });
	expect(describeVersion("main-05330aff964f-5961798423670", "4").href).toBeUndefined();
});
