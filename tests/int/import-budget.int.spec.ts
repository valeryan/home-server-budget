import { importBudget } from '@/domain/import/importBudget'
import { countLineUse, parseBudgetSheet, suggestPayees } from '@/domain/import/parseBudgetSheet'
import type { ImportBill, ImportRequest } from '@/domain/import/types'
import { getRecurringScheduleOptions, getSchedule } from '@/domain/schedules'
import { getOccurrences } from '@/domain/schedules/utils'
import { describe, expect, it } from 'vitest'
import { fakePayload } from '../helpers/fakePayload'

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

const tab = (...transactions: [string | null, string][]) => [
  ['INCOME', 'Budget', 'Payee', 'Category'],
  ...transactions.map(([payee, category]) => ['Line', 0, payee, category]),
]
const context = {
  use: countLineUse([
    tab(['Shop', 'Groceries'], ['Market', 'groceries '], ['Bank', 'House Payment']),
    tab(['Shop', 'Groceries'], ['Bank', 'House Payment']),
    // Paid twice once, which doesn't make it a spending limit
    tab(['Bank', 'House Payment'], ['Bank', 'House Payment']),
  ]),
  categories: { income: ['Other Income', 'refunds'], expense: ['Other', 'Dining'] },
}
const parse = (today = '2026-12-28') => parseBudgetSheet('Week 1', rows, context, today)!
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

  it('gives a line its own category only when the app has it or it is a spending limit', () => {
    expect(line('House Payment').categoryName).toBe('Other')
    expect(line('Wages & Tips').categoryName).toBe('Other Income')
    expect(line('Refunds').categoryName).toBe('Refunds')
    expect(line('Dining')).toMatchObject({ expenseMode: 'single', categoryName: 'Dining' })
  })

  it('takes a line with several purchases in most budgets for a spending limit', () => {
    expect(line('Groceries')).toMatchObject({
      expenseMode: 'fund',
      categoryName: 'Groceries',
      used: 3,
    })
    expect(line('House Payment')).toMatchObject({ expenseMode: 'single', used: 4 })
    expect(line('Trash')).toMatchObject({ expenseMode: 'single', used: 0 })
  })

  it('picks the lines with an amount', () => {
    expect(line('House Payment')).toMatchObject({ frequency: 'every_budget', include: true })
    expect(line('Dining').include).toBe(false)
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
    expect(parseBudgetSheet('Help', [['Instructions']], context)).toBeNull()
    expect(parseBudgetSheet('Empty', [], context)).toBeNull()
  })
})

describe('suggestPayees', () => {
  it('counts names across tabs, ignoring case, stray punctuation and transfers', () => {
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

const pay: ImportBill = { ...line('Wages & Tips'), frequency: 'biweekly', date: '2026-12-18' }

const run = (payload: ReturnType<typeof fakePayload>, request: Partial<ImportRequest> = {}) =>
  importBudget(payload as never, {
    account: { name: 'Checking', balance: 500 },
    budgets: { frequency: 'biweekly', date: '2026-12-18' },
    bills: [pay, withDue('House Payment'), withDue('Prime')],
    categories: [
      { itemType: 'expense', name: 'Dining' },
      { itemType: 'income', name: 'Refunds' },
    ],
    payees: ['Prime', 'Corner Shop'],
    ...request,
  })

const names = (docs: Record<string, unknown>[]) => docs.map((doc) => doc.name)

describe('importBudget', () => {
  it('sets up an empty app', async () => {
    const payload = fakePayload({ 'expense-categories': [{ id: 'other', name: 'other' }] })
    const result = await run(payload)

    expect(result).toMatchObject({ created: 3, skipped: [] })
    expect(payload.db.accounts).toMatchObject([
      { name: 'Checking', startingBalance: 500, currentBalance: 500, isDefault: true },
    ])
    expect(names(payload.db['expense-categories'])).toEqual(['other', 'Dining'])
    expect(names(payload.db['income-categories'])).toEqual(['Other Income', 'Refunds'])
    expect(names(payload.db.payees)).toEqual(['Prime', 'Corner Shop'])
    expect(payload.db['recurring-items']).toMatchObject([
      {
        name: 'Wages & Tips',
        scheduleType: 'biweekly',
        anchorDate: '2026-12-18T00:00:00.000Z',
        payee: null,
      },
      { name: 'House Payment', expenseCategory: 'other', payee: null },
      { name: 'Prime', payee: payload.db.payees[0].id },
    ])
    expect(payload.db['budget-schedules']).toMatchObject([
      {
        account: result.accountId,
        scheduleType: 'biweekly',
        anchorDate: '2026-12-18T00:00:00.000Z',
      },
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

  it('skips items that were moved to another account or made a transfer', async () => {
    const payload = fakePayload()
    await run(payload)
    const items = payload.db['recurring-items']
    items[1].account = 'credit-line'
    Object.assign(items[2], { itemType: 'transfer', account: null })

    expect(await run(payload)).toMatchObject({ created: 0 })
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
    ['no payday', { bills: [{ ...pay, date: '' }] }, 'Wages & Tips'],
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
      return (
        getOccurrences(
          item.scheduleType as string,
          item,
          new Date(`${start}T00:00:00.000Z`),
          new Date(`${end}T23:59:59.999Z`),
        ).length > 0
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
      const { requiredFields } = getSchedule(item.name as string)!
      for (const group of requiredFields) {
        for (const field of 'fields' in group ? group.fields : []) {
          expect(item).toHaveProperty([(field as { name: string }).name])
        }
      }
    }
  })
})
