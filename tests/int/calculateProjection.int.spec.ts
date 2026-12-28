import { beforeEach, describe, expect, it, vi } from 'vitest'
import { calculateBudgetProjection } from '@/domain/budgets/calculateProjection'

vi.mock('@/domain/budgets/calculateStartingBalance', () => ({
  calculateStartingBalance: vi.fn().mockResolvedValue(0),
}))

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
      projection.items.income.some(
        (item) => item.isActual === false && item.recurringItemId === 'rec-1',
      ),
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
      recurringItemId: 'rec-fund',
      categoryName: 'Food',
      recurringMode: 'fund',
      isActual: false,
    })
    expect(projection.items.expenses).toHaveLength(0)
    expect(projection.expenses).toBe(600)
    expect(projection.expenseCount).toBe(1)
  })

  const fund = (id: string, amount: number) => ({
    id,
    itemType: 'expense',
    expenseMode: 'fund',
    name: id,
    amount,
    scheduleType: 'monthly',
    expenseCategory: { id: 'cat-food', name: 'Food' },
    account: { id: 'acct-1' },
  })
  const spend = (id: string, amount: number, extra: Record<string, unknown> = {}) => ({
    id,
    type: 'expense',
    amount,
    date: '2026-04-09T12:00:00.000Z',
    account: { id: 'acct-1' },
    expenseDetails: { category: { id: 'cat-food', name: 'Food' } },
    ...extra,
  })

  async function project(
    recurring: unknown[],
    transactions: unknown[],
    budgetItems: unknown[] = [],
  ) {
    payload.find.mockImplementation(async ({ collection }: { collection: string }) => {
      const docs =
        { 'recurring-items': recurring, transactions, 'budget-items': budgetItems }[collection] ??
        []
      return { docs, totalDocs: docs.length }
    })

    return calculateBudgetProjection(payload as never, {
      accountId: 'acct-1',
      budgetId: 'budget-1',
      startDate: '2026-04-01T00:00:00.000Z',
      endDate: '2026-04-30T23:59:59.999Z',
    })
  }

  it('counts spending from a fund once', async () => {
    const projection = await project([fund('groceries', 400)], [spend('tx-1', 130)])
    expect(projection.expenses).toBe(400)
  })

  it('counts actual spending when a fund is overspent', async () => {
    const projection = await project([fund('groceries', 400)], [spend('tx-1', 450)])
    expect(projection.expenses).toBe(450)
  })

  it('combines funds that share a category', async () => {
    const projection = await project(
      [fund('groceries', 400), fund('dining', 100)],
      [spend('tx-1', 130)],
    )
    expect(projection.expenses).toBe(500)
  })

  it('does not draw specific bills in the same category from the fund', async () => {
    const projection = await project(
      [fund('groceries', 400)],
      [spend('linked', 50, { matchedRecurringItem: { id: 'meal-kit' } }), spend('recorded', 25)],
      [{ recurringItem: 'csa-box', transaction: 'recorded', dueDate: '2026-04-09' }],
    )
    expect(projection.expenses).toBe(475)
  })

  it('draws expenses and transfers linked to a fund from it, whatever their category', async () => {
    const allowance = {
      ...fund('allowance', 100),
      expenseCategory: { id: 'cat-allowance', name: 'Allowance' },
    }
    const linked = { matchedRecurringItem: { id: 'allowance' } }
    const transfer = {
      type: 'transfer',
      expenseDetails: undefined,
      transferDetails: { toAccount: { id: 'savings' } },
    }

    const saved = await project([allowance], [spend('moved', 60, { ...transfer, ...linked })])
    expect(saved.expenses).toBe(100)
    expect(saved.items.transfers[0].categoryName).toBe('Allowance')

    const spent = await project([allowance], [spend('lunch', 60, linked)])
    expect(spent.expenses).toBe(100)

    const unlinked = await project([allowance], [spend('moved', 60, transfer)])
    expect(unlinked.expenses).toBe(160)
  })
})
