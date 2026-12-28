import { beforeEach, describe, expect, it, vi } from 'vitest'
import { calculateBudgetProjection } from '@/domain/budgets/calculateProjection'

vi.mock('@/domain/budgets/calculateStartingBalance', () => ({
  calculateStartingBalance: vi.fn().mockResolvedValue(0),
}))

vi.mock('@/domain/schedules', () => ({
  getSchedule: vi.fn(() => ({
    matchesPeriod: () => true,
  })),
}))

vi.mock('@/domain/schedules/utils', async () => {
  const actual = await vi.importActual<typeof import('@/domain/schedules/utils')>(
    '@/domain/schedules/utils',
  )

  return {
    ...actual,
    getFirstOccurrenceDate: vi.fn(() => new Date('2026-04-09T00:00:00.000Z')),
  }
})

describe('calculateBudgetProjection', () => {
  const payload = {
    findByID: vi.fn(),
    find: vi.fn(),
  }

  beforeEach(() => {
    vi.clearAllMocks()

    payload.findByID.mockResolvedValue({
      id: 'acct-1',
      currentBalance: 1000,
    })

    payload.find.mockImplementation(async ({ collection }: { collection: string }) => {
      if (collection === 'budget-items') return { docs: [], totalDocs: 0 }

      if (collection === 'recurring-items') {
        return {
          docs: [
            {
              id: 'rec-1',
              itemType: 'income',
              name: 'Monthly Paycheck',
              amount: 2500,
              scheduleType: 'monthly',
              incomeCategory: { id: 'cat-1', name: 'Regular Pay' },
              payee: { id: 'payee-1', name: 'Acme Corp' },
              account: { id: 'acct-1' },
            },
          ],
          totalDocs: 1,
        }
      }

      if (collection === 'transactions') return { docs: [], totalDocs: 0 }

      return { docs: [], totalDocs: 0 }
    })
  })

  it('keeps recurring items pending when there is no actualized budget item or linked transaction', async () => {
    const projection = await calculateBudgetProjection(payload as never, {
      accountId: 'acct-1',
      budgetId: 'budget-1',
      startDate: '2026-04-01T00:00:00.000Z',
      endDate: '2026-04-30T23:59:59.999Z',
    })

    expect(projection.items.income).toHaveLength(1)
    expect(projection.items.income[0].isActual).toBe(false)
    expect(projection.items.income[0].recurringItemId).toBe('rec-1')
  })

  it('treats recurring items as actualized when a transaction in the period is linked to them', async () => {
    payload.find.mockImplementation(async ({ collection }: { collection: string }) => {
      if (collection === 'budget-items') return { docs: [], totalDocs: 0 }

      if (collection === 'recurring-items') {
        return {
          docs: [
            {
              id: 'rec-1',
              itemType: 'income',
              name: 'Monthly Paycheck',
              amount: 2500,
              scheduleType: 'monthly',
              incomeCategory: { id: 'cat-1', name: 'Regular Pay' },
              payee: { id: 'payee-1', name: 'Acme Corp' },
              account: { id: 'acct-1' },
            },
          ],
          totalDocs: 1,
        }
      }

      if (collection === 'transactions') {
        return {
          docs: [
            {
              id: 'tx-1',
              type: 'income',
              amount: 2650.5,
              date: '2026-04-09T12:00:00.000Z',
              account: { id: 'acct-1' },
              description: 'Electronic Deposit ACME / CORP 1000000000 VE - PAYROLL',
              incomeDetails: { category: { id: 'cat-1', name: 'Regular Pay' } },
              matchedRecurringItem: { id: 'rec-1' },
            },
          ],
          totalDocs: 1,
        }
      }

      return { docs: [], totalDocs: 0 }
    })

    const projection = await calculateBudgetProjection(payload as never, {
      accountId: 'acct-1',
      budgetId: 'budget-1',
      startDate: '2026-04-01T00:00:00.000Z',
      endDate: '2026-04-30T23:59:59.999Z',
    })

    expect(projection.items.income).toHaveLength(1)
    expect(projection.items.income[0].isActual).toBe(true)
    expect(projection.items.income[0].recurringItemId).toBe('rec-1')
    expect(
      projection.items.income.some((item) => item.isActual === false && item.id === 'rec-1'),
    ).toBe(false)
  })

  it('keeps fund-style expense items in category planning without showing them as pending', async () => {
    payload.find.mockImplementation(async ({ collection }: { collection: string }) => {
      if (collection === 'budget-items') return { docs: [], totalDocs: 0 }

      if (collection === 'recurring-items') {
        return {
          docs: [
            {
              id: 'rec-fund',
              itemType: 'expense',
              expenseMode: 'fund',
              name: 'Groceries',
              amount: 600,
              scheduleType: 'monthly',
              expenseCategory: { id: 'cat-food', name: 'Food' },
              account: { id: 'acct-1' },
            },
          ],
          totalDocs: 1,
        }
      }

      if (collection === 'transactions') return { docs: [], totalDocs: 0 }

      return { docs: [], totalDocs: 0 }
    })

    const projection = await calculateBudgetProjection(payload as never, {
      accountId: 'acct-1',
      budgetId: 'budget-1',
      startDate: '2026-04-01T00:00:00.000Z',
      endDate: '2026-04-30T23:59:59.999Z',
    })

    expect(projection.plannedItems.expenses).toHaveLength(1)
    expect(projection.plannedItems.expenses[0]).toMatchObject({
      id: 'rec-fund',
      categoryName: 'Food',
      recurringMode: 'fund',
      isActual: false,
    })
    expect(projection.items.expenses).toHaveLength(0)
    expect(projection.expenses).toBe(600)
    expect(projection.expenseCount).toBe(1)
  })
})
