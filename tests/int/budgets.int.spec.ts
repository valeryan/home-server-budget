import { autoAdvanceBudgets, realignBudgets } from '@/domain/budgets/autoAdvance'
import { calculateBudgetProjection } from '@/domain/budgets/calculateProjection'
import { getScheduleOptions } from '@/domain/schedules'
import type { BudgetSchedule } from '@/payload-types'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { fakePayload } from '../helpers/fakePayload'

type Doc = Record<string, unknown>

const iso = (day: string) => `${day}T00:00:00.000Z`

beforeEach(() => {
  vi.useFakeTimers({ now: new Date('2026-12-28T12:00:00.000Z') })
})
afterEach(() => vi.useRealTimers())

describe('budget automation', () => {
  const schedule = (fields: Doc = {}) => ({
    id: 'schedule',
    account: 'checking',
    isActive: true,
    lookAhead: 1,
    budgetNamePattern: 'Budget {start} - {end}',
    scheduleType: 'biweekly',
    anchorDate: iso('2026-12-17'),
    ...fields,
  })

  const setUp = async (fields?: Doc) => {
    const payload = fakePayload({ 'budget-schedules': [schedule(fields)] })
    await autoAdvanceBudgets(payload as never, 'checking')
    return payload
  }
  const list = (payload: ReturnType<typeof fakePayload>) =>
    payload.db.budgets.map(
      (b) => `${String(b.startDate).slice(0, 10)} ${String(b.endDate).slice(0, 10)} ${b.status}`,
    )
  const change = async (payload: ReturnType<typeof fakePayload>, fields: Doc) => {
    const previous = payload.db['budget-schedules'][0]
    const next = { ...previous, ...fields }
    payload.db['budget-schedules'] = [next]
    await realignBudgets(
      payload as never,
      next as unknown as BudgetSchedule,
      previous as unknown as BudgetSchedule,
    )
  }

  const data = { dayOfWeek: '5', anchorDate: iso('2026-12-18'), dayOfMonth: '18', month: '12' }
  const first = {
    weekly: '2026-12-25 2026-12-31 active',
    biweekly: '2026-12-18 2026-12-31 active',
    monthly: '2026-12-18 2027-01-17 active',
    bimonthly_1_15: '2026-12-15 2026-12-31 active',
    bimonthly_15_last: '2026-12-15 2026-12-30 active',
    quarterly: '2026-12-18 2027-03-17 active',
    semiannually: '2026-12-18 2027-06-17 active',
    annually: '2026-12-18 2027-12-17 active',
  }

  it.each(getScheduleOptions().map(({ value }) => value))(
    'begins with the budget covering today when %s',
    async (scheduleType) => {
      const budgets = list(await setUp({ ...data, scheduleType }))
      expect(budgets).toEqual([first[scheduleType], expect.stringContaining('planning')])
    },
  )

  it('does not plan more budgets each time it runs', async () => {
    const payload = await setUp()
    vi.setSystemTime(new Date('2026-12-30T12:00:00.000Z'))
    await autoAdvanceBudgets(payload as never, 'checking')
    await autoAdvanceBudgets(payload as never, 'checking')
    expect(list(payload)).toEqual([
      '2026-12-17 2026-12-30 active',
      '2026-12-31 2027-01-13 planning',
    ])
  })

  it('catches up after a long break', async () => {
    const payload = await setUp()
    vi.setSystemTime(new Date('2027-02-01T12:00:00.000Z'))
    await autoAdvanceBudgets(payload as never, 'checking')
    expect(list(payload)).toEqual([
      '2026-12-17 2026-12-30 closed',
      '2026-12-31 2027-01-13 closed',
      '2027-01-14 2027-01-27 closed',
      '2027-01-28 2027-02-10 active',
      '2027-02-11 2027-02-24 planning',
    ])
  })

  it('moves every current and future budget when none has been used', async () => {
    const payload = await setUp()
    await change(payload, { anchorDate: iso('2026-12-24') })
    expect(list(payload)).toEqual([
      '2026-12-24 2027-01-06 active',
      '2027-01-07 2027-01-20 planning',
    ])
  })

  it.each<[string, (payload: ReturnType<typeof fakePayload>) => void]>([
    [
      'a transaction',
      ({ db }) => (db.transactions = [{ account: 'checking', date: iso('2026-12-30') }]),
    ],
    [
      'an incoming transfer',
      ({ db }) =>
        (db.transactions = [
          { account: 'x', transferDetails: { toAccount: 'checking' }, date: iso('2026-12-17') },
        ]),
    ],
    ['a planned item', ({ db }) => (db['budget-items'] = [{ budget: db.budgets[0].id }])],
    ['notes', ({ db }) => (db.budgets[0].notes = { root: {} })],
    ['a name of its own', ({ db }) => (db.budgets[0].name = 'Christmas')],
  ])('keeps a budget with %s and leads into the new dates', async (_, use) => {
    const payload = await setUp()
    use(payload)
    const before = structuredClone(payload.db.budgets[0])
    await change(payload, { anchorDate: iso('2026-12-24') })

    expect(payload.db.budgets[0]).toEqual(before)
    expect(list(payload)).toEqual([
      '2026-12-17 2026-12-30 active',
      '2026-12-31 2027-01-06 planning',
    ])
    vi.setSystemTime(new Date('2027-01-01T12:00:00.000Z'))
    await autoAdvanceBudgets(payload as never, 'checking')
    expect(list(payload).at(-1)).toBe('2027-01-07 2027-01-20 planning')
  })

  it('leaves budgets alone when something else changes', async () => {
    const payload = await setUp()
    await change(payload, { name: 'Renamed', lookAhead: 3 })
    expect(payload.delete).not.toHaveBeenCalled()
  })
})

describe('recurring items in a budget', () => {
  const item = (fields: Doc): Doc => ({
    id: 'pay',
    name: 'Pay',
    itemType: 'income',
    amount: 1000,
    account: 'checking',
    isActive: true,
    scheduleType: 'biweekly',
    anchorDate: iso('2027-01-01'),
    ...fields,
  })
  const bill = (fields: Doc) => item({ id: 'bill', name: 'Bill', itemType: 'expense', ...fields })
  const paid = (id: string, day: string, fields: Doc = {}): Doc => ({
    id,
    account: 'checking',
    type: 'income',
    amount: 1000,
    date: iso(day),
    matchedRecurringItem: 'pay',
    ...fields,
  })

  const january = { start: '2027-01-01', end: '2027-01-31' }
  const project = (
    recurring: Doc[],
    transactions: Doc[] = [],
    { start, end } = january,
    budgetItems: Doc[] = [],
  ) =>
    calculateBudgetProjection(
      fakePayload({
        accounts: [{ id: 'checking', startingBalance: 0 }],
        budgets: [{ id: 'budget', account: 'checking', status: 'active' }],
        'recurring-items': recurring,
        'budget-items': budgetItems,
        transactions,
      }) as never,
      { accountId: 'checking', budgetId: 'budget', startDate: iso(start), endDate: iso(end) },
    )
  const pending = (items: { isActual?: boolean; dueDate?: string | null }[]) =>
    items.filter((i) => !i.isActual).map((i) => i.dueDate?.slice(0, 10))

  it('counts every paycheck in a monthly budget', async () => {
    const projection = await project([item({})])
    expect(projection.income).toBe(3000)
    expect(pending(projection.items.income)).toEqual(['2027-01-01', '2027-01-15', '2027-01-29'])
    expect(new Set(projection.items.income.map((i) => i.id)).size).toBe(3)
  })

  it('settles only the paycheck a transaction is for', async () => {
    const projection = await project([item({})], [paid('t1', '2027-01-14', { amount: 1100 })])
    expect(projection.income).toBe(3100)
    expect(pending(projection.items.income)).toEqual(['2027-01-01', '2027-01-29'])
    expect(projection.plannedItems.income).toHaveLength(3)
  })

  it('goes by the due date an item was recorded for, not the day it was paid', async () => {
    const projection = await project([item({})], [paid('t1', '2027-01-15')], january, [
      {
        budget: 'budget',
        recurringItem: 'pay',
        transaction: 't1',
        isActualized: true,
        dueDate: iso('2027-01-01'),
      },
    ])
    expect(pending(projection.items.income)).toEqual(['2027-01-15', '2027-01-29'])
  })

  it('multiplies spending limits that repeat within the budget', async () => {
    const groceries = bill({
      expenseMode: 'fund',
      expenseCategory: 'food',
      amount: 100,
      scheduleType: 'weekly',
      dayOfWeek: '1',
    })
    const spent = paid('t1', '2027-01-05', {
      type: 'expense',
      amount: 150,
      matchedRecurringItem: null,
      expenseDetails: { category: 'food' },
    })
    expect((await project([groceries], [spent])).expenses).toBe(400)
  })

  it('counts an every-budget item once and ignores payments from the last budget', async () => {
    const tithe = bill({ scheduleType: 'every_budget' })
    const last = paid('t0', '2026-12-30', { type: 'expense', matchedRecurringItem: 'bill' })
    expect((await project([tithe], [last])).expenses).toBe(1000)
  })

  describe('near the edge of a budget', () => {
    const monthly = (dayOfMonth: string) => bill({ scheduleType: 'monthly', dayOfMonth })
    const payment = (id: string, day: string) =>
      paid(id, day, { type: 'expense', matchedRecurringItem: 'bill' })

    it('does not plan a bill again that was paid early', async () => {
      const { expenses } = await project([monthly('2')], [payment('t', '2026-12-29')])
      expect(expenses).toBe(0)
    })

    it('does not take a late payment for the next one', async () => {
      const weekly = bill({ scheduleType: 'weekly', dayOfWeek: '4' })
      // Due Thursday the 31st and paid on Friday. The next is due on the 7th.
      const projection = await project([weekly], [payment('t', '2027-01-01')])
      expect(pending(projection.items.expenses)[0]).toBe('2027-01-07')
    })

    it('settles a bill paid weeks away from its due date in the same budget', async () => {
      const projection = await project([monthly('3')], [payment('t', '2027-01-25')])
      expect(pending(projection.items.expenses)).toEqual([])
    })
  })

  it('starts a planned budget from where the one before it is heading', async () => {
    const payload = fakePayload({
      accounts: [{ id: 'checking', startingBalance: 500 }],
      budgets: [
        { id: 'now', status: 'active', startDate: iso('2027-01-01'), endDate: iso('2027-01-14') },
        {
          id: 'next',
          status: 'planning',
          startDate: iso('2027-01-15'),
          endDate: iso('2027-01-28'),
        },
      ].map((budget) => ({ ...budget, account: 'checking' })),
      'recurring-items': [item({})],
    })
    const { startingBalance } = await calculateBudgetProjection(payload as never, {
      accountId: 'checking',
      budgetId: 'next',
      startDate: iso('2027-01-15'),
      endDate: iso('2027-01-28'),
    })
    expect(startingBalance).toBe(1500)
  })
})
