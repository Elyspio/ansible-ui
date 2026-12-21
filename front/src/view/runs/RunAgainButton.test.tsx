import { expect, it, vi } from "vite-plus/test";
import { renderToStaticMarkup } from "react-dom/server";
import { RunAgainButton } from "./RunAgainButton";
import type { Run } from "@/core/api/types";

vi.mock("react-router", () => ({ useNavigate: () => vi.fn() }));
vi.mock("notistack", () => ({ useSnackbar: () => ({ enqueueSnackbar: vi.fn() }) }));
vi.mock("@/core/api/mutations", () => ({ useRepeatRun: () => ({ isPending: false }) }));

it("hides repeat for historical draft runs", () => {
	const run = { draft: { title: "archived" } } as Run;
	expect(renderToStaticMarkup(<RunAgainButton run={run} />)).toBe("");
});
