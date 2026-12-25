import { expect, it } from "vite-plus/test";
import { revealInvisible } from "./DiffView";

it("reveals characters that would hide or reorder a change", () => {
	expect(revealInvisible("+a\u202Eb\u200B\r\u0007")).toBe("+a<U+202E>b<U+200B><U+000D><U+0007>");
});

it("keeps ordinary text, tabs, accents and emoji", () => {
	expect(revealInvisible("+\tnom: é 🚀")).toBe("+\tnom: é 🚀");
});
