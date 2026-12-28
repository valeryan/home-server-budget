import { autoAdvanceBudgets } from '@/domain/budgets/autoAdvance'
import { importBudget } from '@/domain/import/importBudget'
import { parseBudgetSheet, suggestPayees } from '@/domain/import/parseBudgetSheet'
import type { ImportBill, ImportRequest } from '@/domain/import/types'
import { getRecurringScheduleOptions, getSchedule, getScheduleOptions } from '@/domain/schedules'
import { afterEach, describe, expect, it, vi } from 'vitest'

// Made-up amounts in the layout of the Vertex42 weekly budget template
const rows = [
  ['Weekly Budget'],
  [null, 'Budget', 'Actual', 'Difference', null, 'PERIOD START', new Date('2026-12-18')],
  ['Total Income', 2100, 0, -2100],
  ['BUDGET ITEMS', null, null, null, null, 'TRANSACTIONS'],
  ['INCOME', 'Budget', 'Actual', 'Difference', '[42]', 'Date'],
  ['Wages & Tips', 2000, 0, -2000],
  ['Transfer', 0, 0, 0, '[42]'],
  ['Refunds', 0, 0, 0],
  ['Previous Balance', 100, 0, 0],
  ['EXPENSES', 'Budget', 'Actual', 'Difference'],
  ['House Payment', 1000, 0, 1000, 16],
  ['Trash', 20, 0, 20, 31],
  ['Groceries ', '$1,250.50', 0, 300],
  ['Groceries', 5, 0, 5],
  ['Prime', 99, 0, 99, new Date('2025-06-15')],
  ['Dining', null, 0, 0],
  ['Other_01', null, 0, 0],
  ['Other_02', 25, 0, 25],
  ['[Transfer]', ' - ', ' - ', ' - '],
]

const parse = (today = '2026-12-28') => parseBudgetSheet('Week 1', rows, today)!
const line = (name: string, today?: string) => parse(today).bills.find((b) => b.name === name)!
const withDue = (name: string): ImportBill => ({
  ...line(name),
  date: '2026-12-18',
  ...line(name).due,
})

describe('parseBudgetSheet', () => {
  it('reads the income and expense lists without the template’s bookkeeping rows', () => {
    expect(parse().bills.map((b) => `${b.itemType} ${b.name} ${b.amount}`)).toEqual([
      'income Wages & Tips 2000',
      'income Refunds 0',
      'expense House Payment 1000',
      'expense Trash 20',
      'expense Groceries 1250.5',
      'expense Prime 99',
      'expense Dining 0',
      'expense Other_02 25',
    ])
  })

  it('keeps categories apart from expenses, except for spending limits', () => {
    expect(line('House Payment').categoryName).toBe('Housing')
    expect(line('Wages & Tips').categoryName).toBe('Regular Pay')
    expect(line('Other_02').categoryName).toBe('Other')
    expect(line('Groceries')).toMatchObject({ expenseMode: 'fund', categoryName: 'Groceries' })
  })

  it('picks the lines with an amount', () => {
    expect(line('House Payment')).toMatchObject({ frequency: 'every_budget', include: true })
    expect(line('Dining').include).toBe(false)
  })

  it('gives pay a schedule of its own', () => {
    expect(line('Wages & Tips')).toMatchObject({ frequency: 'biweekly', date: '' })
    expect(line('Refunds').frequency).toBe('every_budget')
  })

  it('offers days and dates after Difference as due dates', () => {
    expect(line('House Payment').due).toEqual({ frequency: 'monthly', date: '2026-12-16' })
    expect(line('Prime').due).toEqual({ frequency: 'annually', date: '2026-06-15' })
    expect(line('Groceries').due).toBeNull()
  })

  it('keeps a bill due on the 31st when imported in a shorter month', () => {
    expect(line('Trash', '2026-02-10').due?.date).toBe('2026-01-31')
  })

  it('ignores tabs that are not a budget', () => {
    expect(parseBudgetSheet('Help', [['Instructions']])).toBeNull()
    expect(parseBudgetSheet('Empty', [])).toBeNull()
  })
})

describe('suggestPayees', () => {
  it('counts names across tabs, ignoring case, stray punctuation and transfers', () => {
    const tab = (...transactions: [string | null, string][]) => [
      ['INCOME', 'Budget', 'Payee', 'Category'],
      ...transactions.map(([payee, category]) => ['Line', 0, payee, category]),
    ]
    expect(
      suggestPayees([
        tab(['Corner Shop', 'Groceries'], ['Cafe /', 'Dining'], ['From Savings', 'Transfer']),
        tab(['corner shop', 'Dining'], ['Corner  Shop ', 'Groceries'], [null, 'Previous Balance']),
        [['No payee column']],
      ]),
    ).toEqual([
      { name: 'Corner Shop', count: 3 },
      { name: 'Cafe', count: 1 },
    ])
  })
})

/** Just enough of Payload to hold documents in memory */
function fakePayload(initial: Record<string, Record<string, unknown>[]> = {}) {
  const db: Record<string, Record<string, unknown>[]> = structuredClone(initial)
  const all = (collection: string) => (db[collection] ??= [])
  return {
    db,
    find: vi.fn(async ({ collection, where = {} }) => {
      const docs = all(collection).filter((doc) =>
        Object.entries(where as Record<string, { equals: unknown }>).every(
          ([field, { equals }]) => doc[field] === equals,
        ),
      )
      return { docs, totalDocs: docs.length }
    }),
    findByID: vi.fn(async ({ collection, id }) => {
      const doc = all(collection).find((d) => d.id === id)
      if (!doc) throw new Error('Not Found')
      return doc
    }),
    create: vi.fn(async ({ collection, data }) => {
      const doc = { id: `${collection}-${all(collection).length + 1}`, ...data }
      all(collection).push(doc)
      return doc
    }),
    update: vi.fn(async ({ collection, id, data }) =>
      Object.assign(all(collection).find((d) => d.id === id)!, data),
    ),
  }
}

const run = (payload: ReturnType<typeof fakePayload>, request: Partial<ImportRequest> = {}) =>
  importBudget(payload as never, {
    account: { name: 'Checking', balance: 500 },
    budgets: { frequency: 'biweekly', date: '2026-12-18' },
    bills: [withDue('Wages & Tips'), withDue('House Payment'), withDue('Prime')],
    categories: ['Dining'],
    payees: ['Prime', 'Corner Shop'],
    ...request,
  })

const names = (docs: Record<string, unknown>[]) => docs.map((doc) => doc.name)

describe('importBudget', () => {
  it('sets up an empty app', async () => {
    const payload = fakePayload({ 'expense-categories': [{ id: 'housing', name: 'housing' }] })
    const result = await run(payload)

    expect(result).toMatchObject({ created: 3, skipped: [] })
    expect(payload.db.accounts).toMatchObject([
      { name: 'Checking', startingBalance: 500, currentBalance: 500, isDefault: true },
    ])
    expect(names(payload.db['expense-categories'])).toEqual(['housing', 'Other', 'Dining'])
    expect(names(payload.db.payees)).toEqual(['Prime', 'Corner Shop'])
    expect(payload.db['recurring-items']).toMatchObject([
      { name: 'Wages & Tips', scheduleType: 'biweekly', dayOfWeek: '5', payee: null },
      { name: 'House Payment', expenseCategory: 'housing', payee: null },
      { name: 'Prime', payee: 'payees-1' },
    ])
    expect(payload.db['budget-schedules']).toMatchObject([
      { account: result.accountId, scheduleType: 'biweekly', dayOfWeek: '5' },
    ])
    expect(payload.db['app-settings']).toMatchObject([{ wizardComplete: true }])
  })

  it('uses the budget schedule an account already has', async () => {
    const payload = fakePayload({
      accounts: [{ id: 'checking', name: 'Checking' }],
      'budget-schedules': [{ id: 'weekly', account: 'checking', scheduleType: 'weekly' }],
    })
    await run(payload, { account: { id: 'checking' }, budgets: null })

    expect(payload.db['budget-schedules']).toHaveLength(1)
    expect(payload.db['recurring-items']).toHaveLength(3)
  })

  it('changes nothing when run again', async () => {
    const payload = fakePayload()
    await run(payload)
    const before = structuredClone(payload.db)
    const result = await run(payload)

    expect(result).toMatchObject({
      created: 0,
      skipped: ['Wages & Tips', 'House Payment', 'Prime'],
    })
    expect(payload.db).toEqual(before)
  })

  it.each([
    ['a bad date', { bills: [{ ...withDue('Prime'), date: '2026-02-30' }] }, 'Prime'],
    ['no budget start', { budgets: { frequency: 'biweekly', date: '' } }, 'budget starts'],
    ['no budget schedule', { budgets: null }, 'how often'],
    [
      'a budget schedule that follows budgets',
      { budgets: { frequency: 'every_budget' as never, date: '' } },
      'how often',
    ],
    ['no payday', { bills: [line('Wages & Tips')] }, 'Wages & Tips'],
    ['no lines', { bills: [] }, 'at least one'],
    ['no balance', { account: { name: 'Checking', balance: NaN } }, 'balance'],
    ['an unknown account', { account: { id: 'nope' } }, 'Not Found'],
  ] satisfies [string, Partial<ImportRequest>, string][])(
    'saves nothing with %s',
    async (_, request, message) => {
      const payload = fakePayload()

      await expect(run(payload, request)).rejects.toThrow(message)
      expect(payload.create).not.toHaveBeenCalled()
    },
  )

  it('stores schedules that place each line in the right pay period', async () => {
    const payload = fakePayload()
    const quarterly: ImportBill = {
      ...line('Trash'),
      name: 'HOA',
      frequency: 'quarterly',
      date: '2026-01-05',
    }
    await run(payload, {
      bills: [withDue('Wages & Tips'), withDue('Prime'), withDue('Trash'), quarterly],
    })

    const falls = (name: string, start: string, end: string) => {
      const item = payload.db['recurring-items'].find((doc) => doc.name === name)!
      return getSchedule(item.scheduleType as string)!.matchesPeriod(
        item,
        new Date(`${start}T00:00:00.000Z`),
        new Date(`${end}T23:59:59.999Z`),
      )
    }

    expect(falls('HOA', '2027-01-01', '2027-01-14')).toBe(true)
    expect(falls('HOA', '2027-02-01', '2027-02-14')).toBe(false)
    expect(falls('Prime', '2027-06-11', '2027-06-24')).toBe(true)
    expect(falls('Trash', '2027-01-18', '2027-01-31')).toBe(true)
  })
  it('can save every schedule recurring items offer', async () => {
    const payload = fakePayload()
    const frequencies = getRecurringScheduleOptions().map(({ value }) => value)
    await run(payload, {
      bills: frequencies.map((frequency) => ({
        ...line('Trash'),
        name: frequency,
        frequency,
        date: '2026-01-05',
      })),
    })

    for (const item of payload.db['recurring-items']) {
      expect(item.scheduleType).toBe(item.name)
      const { requiredFields, matchesPeriod } = getSchedule(item.name as string)!
      for (const group of requiredFields) {
        for (const field of 'fields' in group ? group.fields : []) {
          expect(item).toHaveProperty([(field as { name: string }).name])
        }
      }
      const year = [new Date('2026-01-01T00:00:00Z'), new Date('2026-12-31T00:00:00Z')] as const
      expect(matchesPeriod(item, ...year)).toBe(true)
    }
  })

  describe('budget periods', () => {
    afterEach(() => vi.useRealTimers())

    it('never follow budgets themselves', () => {
      expect(getScheduleOptions().map(({ value }) => value as string)).not.toContain('every_budget')
    })

    it.each(getScheduleOptions().map(({ value }) => value))(
      'start with the one covering today when %s',
      async (frequency) => {
        vi.useFakeTimers({ now: new Date('2026-12-28T12:00:00.000Z') })
        const payload = fakePayload()
        const { accountId } = await run(payload, { budgets: { frequency, date: '2026-12-18' } })
        Object.assign(payload.db['budget-schedules'][0], { lookAhead: 1, budgetNamePattern: '' })
        await autoAdvanceBudgets(payload as never, accountId)

        const periods = payload.db.budgets.map((b) => ({
          status: b.status,
          dates: `${String(b.startDate).slice(0, 10)} ${String(b.endDate).slice(0, 10)}`,
        }))
        expect(periods).toEqual([
          { status: 'active', dates: expect.any(String) },
          { status: 'planning', dates: expect.any(String) },
        ])
        expect(periods[0].dates).toBe(
          {
            weekly: '2026-12-25 2026-12-31',
            biweekly: '2026-12-18 2026-12-31',
            bimonthly_1_15: '2026-12-15 2026-12-31',
            bimonthly_15_last: '2026-12-15 2026-12-31',
            monthly: '2026-12-18 2027-01-17',
            quarterly: '2026-12-18 2027-03-17',
            semiannually: '2026-12-18 2027-06-17',
            annually: '2026-12-18 2027-12-17',
          }[frequency],
        )
      },
    )
  })
})
