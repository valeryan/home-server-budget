import { addDays, getOccurrences, normalizeDate } from '@/domain/schedules/utils'
import type { Budget, BudgetSchedule } from '@/payload-types'
import type { Payload } from 'payload'

/** Long enough to contain an occurrence of every schedule */
const YEAR = 366

interface AdvanceResult {
  closed: number
  activated: number
  created: number
}

const getAccountId = ({ account }: { account: string | { id: string } }) =>
  typeof account === 'string' ? account : account.id

/** Today's date where the server is, in the form schedules use */
function getToday(): Date {
  const now = new Date()
  return new Date(Date.UTC(now.getFullYear(), now.getMonth(), now.getDate()))
}

/** The days a new budget starts */
function getStartDays(schedule: BudgetSchedule, start: Date, end: Date): Date[] {
  const data = schedule as unknown as Record<string, unknown>
  return getOccurrences(schedule.scheduleType, data, start, end)
}

/**
 * The next budget runs until the day before the schedule's next start day. After a schedule
 * change that can make one short budget, which leads from the old dates to the new ones.
 */
function getNextPeriod(schedule: BudgetSchedule, lastEnd: Date) {
  const startDate = addDays(lastEnd, 1)
  const [nextStart] = getStartDays(schedule, addDays(startDate, 1), addDays(startDate, YEAR))
  return { startDate, endDate: addDays(nextStart ?? addDays(startDate, 14), -1) }
}

/**
 * Format budget name from pattern
 */
function formatBudgetName(
  pattern: string | null | undefined,
  startDate: Date,
  endDate: Date,
): string {
  const formatDate = (date: Date) =>
    date.toLocaleDateString('en-US', {
      month: 'short',
      day: 'numeric',
      year: 'numeric',
      timeZone: 'UTC',
    })

  return (pattern || 'Budget {start} - {end}')
    .replace('{start}', formatDate(startDate))
    .replace('{end}', formatDate(endDate))
}

async function findBudgets(payload: Payload, accountId: string): Promise<Budget[]> {
  const { docs } = await payload.find({
    collection: 'budgets',
    where: { account: { equals: accountId } },
    sort: 'startDate',
    depth: 0,
    pagination: false,
  })
  return docs
}

/**
 * Auto-advance budgets for an account based on its schedule
 * - Close expired active budgets
 * - Activate planned budgets that should be active
 * - Create new planned budgets to maintain lookAhead count
 */
export async function autoAdvanceBudgets(
  payload: Payload,
  accountId: string,
): Promise<AdvanceResult> {
  const { docs } = await payload.find({
    collection: 'budget-schedules',
    where: {
      account: { equals: accountId },
      isActive: { equals: true },
    },
    depth: 0,
    limit: 1,
  })

  return docs[0] ? advance(payload, docs[0]) : { closed: 0, activated: 0, created: 0 }
}

async function advance(payload: Payload, schedule: BudgetSchedule): Promise<AdvanceResult> {
  const accountId = getAccountId(schedule)
  const today = getToday()
  const result: AdvanceResult = { closed: 0, activated: 0, created: 0 }

  const getStatus = (startDate: Date, endDate: Date): Budget['status'] => {
    if (endDate < today) return 'closed'
    return startDate <= today ? 'active' : 'planning'
  }

  const budgets = await findBudgets(payload, accountId)
  for (const budget of budgets) {
    const status = getStatus(
      normalizeDate(new Date(budget.startDate)),
      normalizeDate(new Date(budget.endDate)),
    )
    // Someone may have closed a budget early or activated one ahead of time
    const isDue = status === 'closed' || (budget.status === 'planning' && status === 'active')
    if (budget.status === 'closed' || !isDue) continue

    await payload.update({ collection: 'budgets', id: budget.id, data: { status } })
    if (status === 'closed') result.closed++
    else result.activated++
  }

  // Continue from the last budget, or begin with the period that covers today
  const lastBudget = budgets.at(-1)
  let lastEnd = lastBudget
    ? normalizeDate(new Date(lastBudget.endDate))
    : addDays(getStartDays(schedule, addDays(today, -YEAR), today).at(-1) ?? today, -1)
  let planned = budgets.filter((budget) => normalizeDate(new Date(budget.startDate)) > today).length

  // Fill any gap up to today, however many periods were missed, then look ahead
  while (lastEnd < today || planned < (schedule.lookAhead ?? 1)) {
    const { startDate, endDate } = getNextPeriod(schedule, lastEnd)
    const status = getStatus(startDate, endDate)
    if (status === 'planning') planned++
    lastEnd = endDate

    // Another request may have created it in the meantime
    const { totalDocs } = await payload.find({
      collection: 'budgets',
      where: {
        account: { equals: accountId },
        startDate: { equals: startDate.toISOString() },
      },
      limit: 1,
    })
    if (totalDocs > 0) continue

    await payload.create({
      collection: 'budgets',
      data: {
        name: formatBudgetName(schedule.budgetNamePattern, startDate, endDate),
        startDate: startDate.toISOString(),
        endDate: endDate.toISOString(),
        status,
        account: accountId,
      },
    })
    result.created++
  }

  return result
}

const SCHEDULE_FIELDS = [
  'scheduleType',
  'anchorDate',
  'dayOfWeek',
  'dayOfMonth',
  'month',
] as const satisfies (keyof BudgetSchedule)[]

/**
 * Moves budgets to a schedule's new dates after it changes. Only current and future budgets
 * that nobody has used are replaced. The rest keep their dates and everything in them, and
 * the new dates start after the last of those.
 */
export async function realignBudgets(
  payload: Payload,
  schedule: BudgetSchedule,
  previous: BudgetSchedule,
): Promise<void> {
  const changed = SCHEDULE_FIELDS.some(
    (field) => (schedule[field] ?? null) !== (previous[field] ?? null),
  )
  if (!changed || !schedule.isActive) return

  const today = getToday()
  const budgets = await findBudgets(payload, getAccountId(schedule))
  for (const budget of budgets.reverse()) {
    const isPast = normalizeDate(new Date(budget.endDate)) < today
    if (isPast || (await isUsed(payload, budget, previous.budgetNamePattern))) break
    await payload.delete({ collection: 'budgets', id: budget.id })
  }

  await advance(payload, schedule)
}

/** Whether a budget holds anything that isn't there from when it was created */
async function isUsed(
  payload: Payload,
  budget: Budget,
  namePattern: string | null | undefined,
): Promise<boolean> {
  const startDate = normalizeDate(new Date(budget.startDate))
  const endDate = normalizeDate(new Date(budget.endDate))
  if (
    budget.notes ||
    budget.status === 'closed' ||
    budget.name !== formatBudgetName(namePattern, startDate, endDate)
  ) {
    return true
  }

  const accountId = getAccountId(budget)
  const [items, transactions] = await Promise.all([
    payload.find({
      collection: 'budget-items',
      where: { budget: { equals: budget.id } },
      limit: 1,
    }),
    payload.find({
      collection: 'transactions',
      where: {
        and: [
          { date: { greater_than_equal: startDate.toISOString() } },
          { date: { less_than: addDays(endDate, 1).toISOString() } },
          {
            or: [
              { account: { equals: accountId } },
              { 'transferDetails.toAccount': { equals: accountId } },
            ],
          },
        ],
      },
      limit: 1,
    }),
  ])
  return items.totalDocs > 0 || transactions.totalDocs > 0
}

/**
 * Check and auto-advance budgets for all active schedules
 */
export async function autoAdvanceAllBudgets(payload: Payload) {
  const schedules = await payload.find({
    collection: 'budget-schedules',
    where: {
      isActive: { equals: true },
    },
  })

  const results = []

  for (const schedule of schedules.docs) {
    const accountId = getAccountId(schedule)
    const result = await autoAdvanceBudgets(payload, accountId)
    results.push({ accountId, ...result })
  }

  return results
}
