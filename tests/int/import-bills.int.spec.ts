import { createBills } from '@/domain/import/createBills'
import { parseWorkbook } from '@/domain/import/parseWorkbook'
import type { ImportBill } from '@/domain/import/types'
import { getSchedule } from '@/domain/schedules'
import { describe, expect, it, vi } from 'vitest'

// Made-up amounts in the layout of the Vertex42 weekly budget template.
// Rows are [name, budget, actual, due].
type Line = [string, unknown?, number?, unknown?]

function tab(name: string, income: Line[], expenses: Line[]) {
  const row = ([label, budget = null, actual = 0, due = null]: Line) => [
    label,
    budget,
    actual,
    0,
    due,
  ]
  return {
    name,
    rows: [
      ['Weekly Budget'],
      // Left unchanged when tabs are copied, so it must not be used
      [null, 'Budget', 'Actual', 'Difference', null, 'PERIOD START', new Date('2022-05-01')],
      ['Total Income', 2100, 0, -2100],
      ['INCOME', 'Budget', 'Actual', 'Difference', '[42]', 'Date'],
      ...income.map(row),
      ['EXPENSES', 'Budget', 'Actual', 'Difference'],
      ...expenses.map(row),
    ],
  }
}

const usualTab = tab(
  'Usual',
  [
    ['Wages & Tips', 2000],
    ['Transfer', 0],
    ['Previous Balance', 100],
  ],
  [
    ['House Payment', 1000, 0, 16],
    ['Trash', 20, 0, 31],
    ['Groceries', '$1,250.50'],
    ['HOA, 1,4,7,10', 90, 0, 5],
    ['Domain, 4-29', 12],
    ['Prime', 99, 0, new Date('2025-06-15')],
    ['Property Taxes, May', 300],
    ['VPN 4-2026', 60],
    ['Life 360', 8, 0, 12],
    ['Tithing', 50],
    ['Water, 2,5', 30, 0, 9],
    ['Orthodontist'],
    ['Other_01', 25],
    ['[Transfer]', ' - '],
  ],
)

const parse = (tabs: Parameters<typeof parseWorkbook>[0], today = '2026-12-28') =>
  parseWorkbook(tabs, today)

const bill = (name: string, today?: string): ImportBill & { include: boolean; note: string } => {
  const found = parse([usualTab], today)[0].bills.find((b) => b.name === name)!
  return { ...found, accountId: 'checking', note: found.note ?? '' }
}

describe('parseWorkbook', () => {
  it('reads income and expenses and leaves out rows that are not bills', () => {
    expect(parse([usualTab])[0].bills.map((b) => `${b.itemType} ${b.name}`)).toEqual([
      'income Wages & Tips',
      'expense House Payment',
      'expense Trash',
      'expense Groceries',
      'expense HOA',
      'expense Domain',
      'expense Prime',
      'expense Property Taxes',
      'expense VPN',
      'expense Life 360',
      'expense Tithing',
      'expense Water',
      'expense Orthodontist',
    ])
  })

  it('works out how often each one happens', () => {
    const schedule = (name: string) => [bill(name).frequency, bill(name).firstDate]

    expect(schedule('House Payment')).toEqual(['monthly', '2026-12-16'])
    expect(schedule('Life 360')).toEqual(['monthly', '2026-12-12'])
    expect(schedule('HOA')).toEqual(['quarterly', '2026-01-05'])
    expect(schedule('Domain')).toEqual(['annually', '2026-04-29'])
    expect(schedule('Prime')).toEqual(['annually', '2026-06-15'])
    expect(schedule('Property Taxes')).toEqual(['annually', '2026-05-01'])
    expect(schedule('VPN')).toEqual(['annually', '2026-04-01'])
  })

  it('keeps a bill due on the 31st when imported in a shorter month', () => {
    expect(bill('Trash', '2026-02-10').firstDate).toBe('2026-01-31')
  })

  it('uses the sheet’s own lines as categories', () => {
    expect(bill('House Payment').categoryName).toBe('House Payment')
    expect(bill('Groceries')).toMatchObject({
      expenseMode: 'fund',
      categoryName: 'Groceries',
      amount: 1250.5,
    })
  })

  it('points out guesses and does not pick rows it cannot schedule or price', () => {
    expect(bill('Tithing')).toMatchObject({ include: true, note: expect.stringContaining('guess') })
    expect(bill('Property Taxes').note).toContain('guess')
    expect(bill('Orthodontist')).toMatchObject({ include: false, note: 'No amount in the sheet.' })
    expect(bill('Water')).toMatchObject({ include: false, note: expect.stringContaining('2, 5') })
  })

  it('ignores tabs that are not a budget', () => {
    expect(
      parse([
        { name: 'Help', rows: [['Instructions']] },
        { name: 'Empty', rows: [] },
      ]),
    ).toEqual([])
  })

  it('offers the newest paycheck first, dated by its tab name', () => {
    const sheets = parse([
      tab('9-24-2026', [['Pay', 100]], []),
      tab('12-17-2026', [['Pay', 100]], []),
    ])

    expect(sheets.map((s) => s.name)).toEqual(['12-17-2026', '9-24-2026'])
    expect(sheets[0].bills[0]).toMatchObject({ frequency: 'biweekly', firstDate: '2026-12-17' })
  })

  describe('with usual-bill tabs and past paychecks', () => {
    const paycheck = (date: string, phone: number, once = 0) =>
      tab(
        date,
        [
          ['Pay', 2000, 2000],
          ['Kids', once, once],
        ],
        [
          ['Phone', phone, phone, 20],
          ['Loan', 500, 500, 15],
          ['Mortgage', null, 0, 16],
          ['Dining', 60, 60],
          ['Gifts', once, once],
        ],
      )
    const [usual] = parse([
      tab('Template', [], [['Internet', 80, 0, 13]]),
      tab(
        '1st',
        [
          ['Pay', 2000],
          ['Kids', 0],
        ],
        [
          ['Phone', 100, 0, 20],
          ['Loan', null, 0, 15],
          ['Dining'],
          ['Mortgage', 1500, 0, 16],
          ['Gifts', 20],
        ],
      ),
      tab(
        '2nd',
        [
          ['Pay', 2000],
          ['Kids', 200],
        ],
        [
          ['Loan', 400, 0, 15],
          ['Gifts', 20],
        ],
      ),
      tab('12-31-2026', [['Pay', 2000]], []), // Set up, but nothing paid yet
      paycheck('12-17-2026', 130, 20),
      ...['12-03', '11-19', '11-05', '10-22', '10-08'].map((d, i) =>
        paycheck(`${d}-2026`, i % 2 ? 100 : 0),
      ),
    ])
    const find = (name: string) => usual.bills.find((b) => b.name === name)!

    it('combines the usual tabs into one list', () => {
      expect(usual.name).toBe('Usual bills (1st + 2nd + Template)')
      expect(usual.bills.map((b) => b.name)).toEqual([
        'Kids',
        'Pay',
        'Dining',
        'Gifts',
        'Internet',
        'Loan',
        'Mortgage',
        'Phone',
      ])
      expect(find('Pay')).toMatchObject({ frequency: 'biweekly', firstDate: '2026-12-31' })
      expect(find('Gifts')).toMatchObject({ frequency: 'biweekly', note: null })
    })

    it('treats something listed for only one of the two paychecks as monthly', () => {
      expect(find('Kids')).toMatchObject({
        amount: 200,
        frequency: 'monthly',
        firstDate: '2026-12-17',
      })
    })

    it('uses what was really paid to correct and question the list', () => {
      expect(find('Loan')).toMatchObject({
        frequency: 'biweekly',
        note: expect.stringContaining('6 of the last 6'),
      })
      expect(find('Phone').note).toBe('Was $130.00 on 12/17/2026.')
      expect(find('Dining').note).toContain('Averaged $60.00')
      expect(find('Mortgage')).toMatchObject({
        include: false,
        note: expect.stringContaining('Never paid in 6'),
      })
    })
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
  createBills(payload as never, bills)

const created = (payload: ReturnType<typeof fakePayload>, collection: string) =>
  payload.create.mock.calls
    .map(([args]) => args as unknown as { collection: string; data: Record<string, unknown> })
    .filter((args) => args.collection === collection)
    .map((args) => args.data)

describe('createBills', () => {
  it('reuses categories by name and creates missing ones once', async () => {
    const payload = fakePayload()
    const fuel = { ...bill('Groceries'), name: 'Snacks' }
    await save(payload, [
      { ...bill('House Payment'), categoryName: 'housing' },
      bill('Groceries'),
      fuel,
    ])

    expect(created(payload, 'expense-categories')).toEqual([{ name: 'Groceries' }])
    expect(created(payload, 'recurring-items')[0]).toMatchObject({
      name: 'House Payment',
      expenseCategory: 'housing',
      account: 'checking',
      scheduleType: 'monthly',
      dayOfMonth: '16',
    })
  })

  it('adds lines without an amount as categories, unless they exist', async () => {
    const payload = fakePayload()
    await createBills(
      payload as never,
      [bill('Tithing')],
      [
        { itemType: 'expense', name: 'Dining' },
        { itemType: 'expense', name: 'housing' },
        { itemType: 'income', name: 'Refunds' },
      ],
    )

    expect(created(payload, 'expense-categories')).toEqual([
      { name: 'Tithing' },
      { name: 'Dining' },
    ])
    expect(created(payload, 'income-categories')).toEqual([{ name: 'Refunds' }])
  })

  it('skips bills the account already has, so importing twice is safe', async () => {
    const payload = fakePayload([
      { itemType: 'expense', name: 'house payment', account: 'checking' },
      { itemType: 'expense', name: 'Trash', account: 'savings' },
    ])
    const result = await save(payload, [
      bill('House Payment'),
      bill('Tithing'),
      bill('Tithing'),
      bill('Trash'),
    ])

    expect(result).toEqual({ created: 2, skipped: ['House Payment', 'Tithing'] })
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
