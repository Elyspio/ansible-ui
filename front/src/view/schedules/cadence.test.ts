import { expect, it } from "vite-plus/test";
import { describeCadence, firstSlot, INTERVALS, toCadence, toForm } from "./cadence";

const now = Date.parse("2026-01-05T04:20:00Z"); // Monday

it("places the first run at the chosen UTC time", () => {
	const at = (everyHours: number, time: string, weekday = 0) => {
		const cadence = toCadence({ everyHours, time, weekday, offsetMinutes: 0 })!;
		expect(cadence.offsetMinutes).toBeLessThan(everyHours * 60);
		const slot = firstSlot(cadence, now);
		return [slot.at.toISOString().slice(0, 16), slot.open];
	};
	expect(at(24, "02:30")).toEqual(["2026-01-06T02:30", false]);
	expect(at(24, "04:00")).toEqual(["2026-01-05T04:00", true]);
	expect(at(6, "14:05")).toEqual(["2026-01-05T08:05", false]);
	expect(at(1, "14:05")).toEqual(["2026-01-05T04:05", true]);
	expect(at(168, "03:00", 3)).toEqual(["2026-01-07T03:00", false]);
	expect(at(168, "03:00", 1)).toEqual(["2026-01-12T03:00", false]);
});

it("keeps every cadence unchanged through the form", () => {
	for (const everyHours of [...INTERVALS, 5, 48])
		for (const offsetMinutes of [0, 5, everyHours * 60 - 1]) {
			const cadence = { everyHours, offsetMinutes };
			expect(toCadence(toForm(cadence))).toEqual(cadence);
		}
	expect(toCadence({ everyHours: 24, time: "", weekday: 0, offsetMinutes: 0 })).toBeNull();
});

it("describes a cadence", () => {
	expect(describeCadence({ everyHours: 1, offsetMinutes: 5 })).toBe("Hourly at :05");
	expect(describeCadence({ everyHours: 168, offsetMinutes: 4 * 1440 + 120 })).toBe(
		"Mondays at 02:00",
	);
	expect(describeCadence({ everyHours: 48, offsetMinutes: 0 })).toBe("Every 48 hours");
});
