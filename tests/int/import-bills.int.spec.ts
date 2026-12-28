import { createBills } from '@/domain/import/createBills'
import { parseBudgetSheet } from '@/domain/import/parseBudgetSheet'
import type { ImportBill } from '@/domain/import/types'
import { getSchedule } from '@/domain/schedules'
import { describe, expect, it, vi } from 'vitest'

// Made-up amounts in the layout of the Vertex42 weekly budget template
const rows = [
  ['Weekly Budget'],
  [null, 'Budget', 'Actual', 'Difference', null, null, 'PERIOD START', new Date('2026-12-18')],
  ['Total Income', 2100, 0, -2100],
  ['BUDGET ITEMS', null, null, null, null, 'TRANSACTIONS'],
  ['INCOME', 'Budget', 'Actual', 'Difference', '[42]', 'Date'],
  ['Wages & Tips', 2000, 0, -2000],
  ['Transfer', 0, 0, 0],
  ['Gifts Received', 0, 0, 0],
  ['Previous Balance', 100, 0, 0],
  ['EXPENSES', 'Budget', 'Actual', 'Difference'],
  ['House Payment', 1000, 0, 1000, 16],
  ['Trash', 20, 0, 20, 31],
  ['Groceries', '$1,250.50', 0, 300],
  ['HOA,1,4,7,10', 90, 0, 90, 5],
  ['Domain, 4-29', 12, 0, 12],
  ['Tithing', 50, 0, 50],
  ['Water, 2,5', 30, 0, 30, 9],
  ['Orthodontist', null, 0, 0],
  ['Other_01', null, 0, 0],
  ['Other_02', 25, 0, 25],
  ['[Transfer]', null, 0, 0],
]

const parse = (today = '2026-12-28') => parseBudgetSheet('12-18', rows, today)!
const bill = (name: string, today?: string) => parse(today).bills.find((b) => b.name === name)!

describe('parseBudgetSheet', () => {
  it('reads income and expenses and leaves out the template’s own rows', () => {
    expect(parse().periodStart).toBe('2026-12-18')
    expect(parse().bills.map((b) => `${b.itemType} ${b.name}`)).toEqual([
      'income Wages & Tips',
      'income Gifts Received',
      'expense House Payment',
      'expense Trash',
      'expense Groceries',
      'expense HOA',
      'expense Domain',
      'expense Tithing',
      'expense Water',
      'expense Orthodontist',
      'expense Other_02',
    ])
  })

  it('works out how often each one happens', () => {
    expect(bill('Wages & Tips')).toMatchObject({ frequency: 'biweekly', firstDate: '2026-12-18' })
    expect(bill('House Payment')).toMatchObject({ frequency: 'monthly', firstDate: '2026-12-16' })
    expect(bill('HOA')).toMatchObject({ frequency: 'quarterly', firstDate: '2026-01-05' })
    expect(bill('Domain')).toMatchObject({ frequency: 'annually', firstDate: '2026-04-29' })
  })

  it('keeps a bill due on the 31st when imported in a shorter month', () => {
    expect(bill('Trash', '2026-02-10').firstDate).toBe('2026-01-31')
  })

  it('gives a spending pot its own category', () => {
    expect(bill('Groceries')).toMatchObject({
      expenseMode: 'fund',
      categoryName: 'Groceries',
      amount: 1250.5,
    })
  })

  it('points out guesses and does not pick rows it cannot schedule or price', () => {
    expect(bill('Tithing')).toMatchObject({ include: true, note: expect.stringContaining('guess') })
    expect(bill('Orthodontist')).toMatchObject({ include: false, note: expect.any(String) })
    expect(bill('Water')).toMatchObject({ include: false, note: expect.stringContaining('2, 5') })
    expect(bill('Gifts Received').include).toBe(false)
  })

  it('ignores tabs that are not a budget', () => {
    expect(parseBudgetSheet('Help', [['Instructions']])).toBeNull()
    expect(parseBudgetSheet('Empty', [])).toBeNull()
  })
})

function fakePayload(existing: object[] = []) {
  const create = vi.fn(async ({ data }) => ({ id: `new-${data.name}`, ...data }))
  const find = vi.fn(async ({ collection }) => ({
    docs:
      collection === 'recurring-items'
        ? existing
        : collection === 'expense-categories'
          ? [{ id: 'housing', name: 'Housing' }]
          : [],
  }))
  return { create, find, findByID: vi.fn().mockResolvedValue({ id: 'checking' }) }
}

const save = (payload: ReturnType<typeof fakePayload>, bills: ImportBill[]) =>
  createBills(payload as never, 'checking', bills)

const created = (payload: ReturnType<typeof fakePayload>, collection: string) =>
  payload.create.mock.calls
    .map(([args]) => args as unknown as { collection: string; data: Record<string, unknown> })
    .filter((args) => args.collection === collection)
    .map((args) => args.data)

describe('createBills', () => {
  it('reuses categories by name and creates missing ones once', async () => {
    const payload = fakePayload()
    const fuel = { ...bill('Groceries'), name: 'Snacks' }
    await save(payload, [bill('House Payment'), bill('Groceries'), fuel])

    expect(created(payload, 'expense-categories')).toEqual([{ name: 'Groceries' }])
    expect(created(payload, 'recurring-items')[0]).toMatchObject({
      name: 'House Payment',
      expenseCategory: 'housing',
      account: 'checking',
      scheduleType: 'monthly',
      dayOfMonth: '16',
    })
  })

  it('skips bills the account already has, so importing twice is safe', async () => {
    const payload = fakePayload([{ itemType: 'expense', name: 'house payment' }])
    const result = await save(payload, [bill('House Payment'), bill('Tithing'), bill('Tithing')])

    expect(result).toEqual({ created: 1, skipped: ['House Payment', 'Tithing'] })
  })

  it('saves nothing when any bill is invalid', async () => {
    const payload = fakePayload()
    const invalid = { ...bill('Tithing'), firstDate: '2026-02-30' }

    await expect(save(payload, [bill('House Payment'), invalid])).rejects.toThrow('Tithing')
    expect(payload.create).not.toHaveBeenCalled()
  })

  it('stores schedules that place each bill in the right pay period', async () => {
    const payload = fakePayload()
    await save(payload, [bill('Wages & Tips'), bill('HOA'), bill('Domain'), bill('Trash')])

    const falls = (name: string, start: string, end: string) => {
      const item = created(payload, 'recurring-items').find((data) => data.name === name)!
      return getSchedule(item.scheduleType as string)!.matchesPeriod(
        item,
        new Date(`${start}T00:00:00.000Z`),
        new Date(`${end}T23:59:59.999Z`),
      )
    }

    expect(falls('Wages & Tips', '2027-01-01', '2027-01-14')).toBe(true)
    expect(falls('HOA', '2027-01-01', '2027-01-14')).toBe(true)
    expect(falls('HOA', '2027-02-01', '2027-02-14')).toBe(false)
    expect(falls('Domain', '2027-04-23', '2027-05-06')).toBe(true)
    expect(falls('Trash', '2027-01-18', '2027-01-31')).toBe(true)
  })
})
