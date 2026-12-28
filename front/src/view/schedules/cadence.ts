/** Slots start at the Unix epoch plus the offset, in UTC, like ScheduleProfile.Slot on the Rebond. */
export interface Cadence {
	everyHours: number;
	offsetMinutes: number;
}

export interface CadenceForm {
	everyHours: number;
	/** 0 is Sunday. Only used by weekly schedules. */
	weekday: number;
	/** "HH:MM" UTC of one of the runs. */
	time: string;
	/** Offset of an interval the form cannot express, kept as is. */
	offsetMinutes: number;
}

const DAY = 1440;
const WEEK_HOURS = 168;
/** 1 January 1970. */
const EPOCH_WEEKDAY = 4;
/** A slot can start during its first 30 minutes. */
const WINDOW = 30 * 60_000;

export const WEEKDAYS = [
	"Sunday",
	"Monday",
	"Tuesday",
	"Wednesday",
	"Thursday",
	"Friday",
	"Saturday",
];

/** Intervals whose runs keep the same time every day or week. */
export const INTERVALS = [1, 2, 3, 4, 6, 8, 12, 24, WEEK_HOURS];

export const isWeekly = (everyHours: number) => everyHours === WEEK_HOURS;

const pad = (value: number) => String(value).padStart(2, "0");
const toTime = (minutes: number) => pad(Math.floor(minutes / 60)) + ":" + pad(minutes % 60);

export function intervalLabel(everyHours: number): string {
	if (everyHours === 1) return "Hourly";
	if (everyHours === 24) return "Daily";
	if (isWeekly(everyHours)) return "Weekly";
	return `Every ${everyHours} hours`;
}

export function describeCadence({ everyHours, offsetMinutes }: Cadence): string {
	const { weekday, time } = toForm({ everyHours, offsetMinutes });
	if (everyHours === 1) return `Hourly at :${pad(offsetMinutes)}`;
	if (everyHours === 24) return `Daily at ${time}`;
	if (isWeekly(everyHours)) return `${WEEKDAYS[weekday]}s at ${time}`;
	return intervalLabel(everyHours);
}

export function toForm({ everyHours, offsetMinutes }: Cadence): CadenceForm {
	return {
		everyHours,
		weekday: (EPOCH_WEEKDAY + Math.floor(offsetMinutes / DAY)) % 7,
		time: toTime(offsetMinutes % DAY),
		offsetMinutes,
	};
}

/** Null when the time is incomplete. */
export function toCadence(form: CadenceForm): Cadence | null {
	const { everyHours } = form;
	if (!INTERVALS.includes(everyHours)) return { everyHours, offsetMinutes: form.offsetMinutes };
	const match = /^([01]\d|2[0-3]):([0-5]\d)$/.exec(form.time);
	if (!match) return null;
	const minutes = Number(match[1]) * 60 + Number(match[2]);
	const days = isWeekly(everyHours) ? (form.weekday - EPOCH_WEEKDAY + 7) % 7 : 0;
	return { everyHours, offsetMinutes: (days * DAY + minutes) % (everyHours * 60) };
}

/** First slot that can still start, and whether it is already open. */
export function firstSlot(
	{ everyHours, offsetMinutes }: Cadence,
	now: number,
): { at: Date; open: boolean } {
	const period = everyHours * 3_600_000;
	const offset = offsetMinutes * 60_000;
	const current = Math.floor((now - offset) / period) * period + offset;
	const open = now < current + WINDOW;
	return { at: new Date(open ? current : current + period), open };
}
