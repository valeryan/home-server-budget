/**
 * Schedule Utility Functions
 *
 * Schedules work in whole calendar days, held as UTC midnight so that time zones and
 * daylight saving never move one.
 */

const DAY_MS = 24 * 60 * 60 * 1000

/** Strips the time from a date */
export function normalizeDate(date: Date): Date {
  return new Date(Date.UTC(date.getUTCFullYear(), date.getUTCMonth(), date.getUTCDate()))
}

export function addDays(date: Date, days: number): Date {
  return new Date(date.getTime() + days * DAY_MS)
}

/** Whole days from one normalized date to another; negative when the second is earlier */
export function daysBetween(from: Date, to: Date): number {
  return Math.round((to.getTime() - from.getTime()) / DAY_MS)
}

function isLastDayOfMonth(day: Date): boolean {
  return addDays(day, 1).getUTCDate() === 1
}

/** A bill due on the 30th falls on the last day of a shorter month */
function isDayOfMonth(day: Date, dayOfMonth: unknown): boolean {
  if (dayOfMonth === 'last') return isLastDayOfMonth(day)
  const target = parseInt(String(dayOfMonth ?? '1'))
  return day.getUTCDate() === target || (isLastDayOfMonth(day) && day.getUTCDate() < target)
}

function readAnchor(data: Record<string, unknown>): Date | null {
  const anchor = new Date(String(data.anchorDate))
  return isNaN(anchor.getTime()) ? null : normalizeDate(anchor)
}

/** Returns a test for whether a schedule falls on a given day. */
function dayTest(scheduleType: string, data: Record<string, unknown>): (day: Date) => boolean {
  const never = () => false

  switch (scheduleType) {
    case 'weekly': {
      const dayOfWeek = parseInt(String(data.dayOfWeek ?? '0'))
      return (day) => day.getUTCDay() === dayOfWeek
    }
    case 'biweekly': {
      const anchor = readAnchor(data)
      return anchor ? (day) => daysBetween(anchor, day) % 14 === 0 : never
    }
    case 'monthly':
      return (day) => isDayOfMonth(day, data.dayOfMonth)
    case 'bimonthly_1_15':
      return (day) => day.getUTCDate() === 1 || day.getUTCDate() === 15
    case 'bimonthly_15_last':
      return (day) => day.getUTCDate() === 15 || isLastDayOfMonth(day)
    case 'quarterly':
    case 'semiannually': {
      const anchor = readAnchor(data)
      if (!anchor) return never
      const every = scheduleType === 'quarterly' ? 3 : 6
      return (day) =>
        (day.getUTCMonth() - anchor.getUTCMonth()) % every === 0 &&
        isDayOfMonth(day, anchor.getUTCDate())
    }
    case 'annually': {
      const month = parseInt(String(data.month ?? '1')) - 1
      return (day) => day.getUTCMonth() === month && isDayOfMonth(day, data.dayOfMonth)
    }
    default:
      return never
  }
}

/**
 * Every day a schedule falls on from start to end, inclusive.
 * "every_budget" has no days of its own, so it falls on the first day.
 */
export function getOccurrences(
  scheduleType: string,
  data: Record<string, unknown>,
  start: Date,
  end: Date,
): Date[] {
  const first = normalizeDate(start)
  if (scheduleType === 'every_budget') return [first]

  const isOn = dayTest(scheduleType, data)
  const length = daysBetween(first, normalizeDate(end)) + 1
  return Array.from({ length: Math.max(length, 0) }, (_, i) => addDays(first, i)).filter(isOn)
}
