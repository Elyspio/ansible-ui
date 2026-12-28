import { expect, it, vi } from "vite-plus/test";
import { renderToStaticMarkup } from "react-dom/server";
import { MemoryRouter } from "react-router";
import type { Schedule } from "@/core/api/schedules";
import { ScheduleRow } from "./SchedulesPage";

vi.mock("@/core/api/schedules", () => ({ usePauseSchedule: () => ({ isPending: false }) }));
vi.mock("./ScheduleDialogs", () => ({
	ScheduleDialog: () => null,
	DeleteScheduleDialog: () => null,
}));
vi.mock("@/view/playbooks/LaunchDialog", () => ({ LaunchDialog: () => null }));

const schedule: Schedule = {
	profile: {
		id: "audit",
		playbook: "audit.yml",
		limit: "web",
		everyHours: 1,
		offsetMinutes: 5,
		timeoutMinutes: 20,
	},
	next: "2026-01-05T05:05:00Z",
	paused: false,
	overdue: true,
	blocked: null,
	skippedAt: null,
	reason: null,
	history: [{ id: "example", createdAt: "2026-01-05T04:05:00Z", status: "Failed" }],
};
function row(s: Schedule) {
	return renderToStaticMarkup(
		<MemoryRouter>
			<ScheduleRow schedule={s} />
		</MemoryRouter>,
	);
}
it("links the latest run and shows its missed success window in UTC", () => {
	const html = row(schedule);
	expect(html).toContain("/runs/example");
	expect(html).toContain("05:05");
	expect(html).toContain("No successful run");
});
it("offers resume and explains a blocked profile", () => {
	const html = row({
		...schedule,
		paused: true,
		blocked: "Revision awaiting approval",
		overdue: false,
	});
	expect(html).toContain("Resume");
	expect(html).toContain("Revision awaiting approval");
	expect(html).not.toContain("Next ");
});
