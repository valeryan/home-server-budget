import { addDays, daysBetween, normalizeDate } from '@/domain/schedules/utils'

/** A payment may belong to a due date just outside its own budget by this many days */
const GRACE_DAYS = 5

/** How far beyond the period to look, so a payment near it can be told from one in it */
export const SETTLE_LOOKAROUND_DAYS = GRACE_DAYS * 2

/** A transaction known to be for a recurring item, and when it was paid or due */
export interface RecurringLink {
  recurringItemId: string
  date: Date
}

interface SettleArgs {
  occurrences: (start: Date, end: Date) => Date[]
  /** False for items that happen whenever a budget starts */
  hasOwnDates: boolean
  /** Dates of the transactions linked to this item */
  dates: Date[]
  periodStart: Date
  periodEnd: Date
}

/**
 * Lists the times an item happens in a period and which of them are paid. Each payment
 * settles one occurrence, closest dates first. A payment and a due date in the same period
 * always go together; across the edge of a period they must be a few days apart.
 */
export function settleOccurrences({
  occurrences,
  hasOwnDates,
  dates,
  periodStart,
  periodEnd,
}: SettleArgs): { date: Date; settled: boolean }[] {
  const start = normalizeDate(periodStart)
  const end = normalizeDate(periodEnd)
  const inPeriod = (date: Date) => date >= start && date <= end

  const due = hasOwnDates
    ? occurrences(addDays(start, -SETTLE_LOOKAROUND_DAYS), addDays(end, SETTLE_LOOKAROUND_DAYS))
    : occurrences(start, end)
  const paid = dates.map(normalizeDate)

  const pairs = due
    .flatMap((dueDate, dueIndex) =>
      paid.map((paidDate, paidIndex) => ({
        dueIndex,
        paidIndex,
        distance: Math.abs(daysBetween(dueDate, paidDate)),
        together: inPeriod(dueDate) && inPeriod(paidDate),
      })),
    )
    .filter(({ distance, together }) => together || (hasOwnDates && distance <= GRACE_DAYS))
    .sort((a, b) => a.distance - b.distance)

  const settled = new Set<number>()
  const used = new Set<number>()
  for (const { dueIndex, paidIndex } of pairs) {
    if (settled.has(dueIndex) || used.has(paidIndex)) continue
    settled.add(dueIndex)
    used.add(paidIndex)
  }

  return due
    .map((date, index) => ({ date, settled: settled.has(index) }))
    .filter(({ date }) => inPeriod(date))
}
