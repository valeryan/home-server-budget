import { flipIfOwed, formatBalance } from '@/domain/accounts/balance'
import { getBudgetRemaining } from '@/domain/budgets/budgetRemaining'
import type { BudgetProjection } from '@/domain/budgets/types'
import { describe, expect, it } from 'vitest'

describe('account balances', () => {
  it('stores a debt as a negative balance and shows it as owed', () => {
    expect(flipIfOwed('loan', 20000)).toBe(-20000)
    expect(flipIfOwed('credit_card', 0)).toBe(0)
    expect(flipIfOwed('checking', 500)).toBe(500)
    expect(formatBalance('loan', -20000)).toBe('$20,000.00 owed')
    expect(formatBalance('loan', 25)).toBe('$25.00 credit')
    expect(formatBalance('checking', -25)).toBe('-$25.00')
  })
})

describe('getBudgetRemaining', () => {
  const remaining = (
    expenses: number[],
    transfers: [
      'in' | 'out',
      number,
      { planned?: boolean; pending?: boolean; limit?: boolean }?,
    ][] = [],
  ) =>
    getBudgetRemaining({
      plannedItems: { expenses: [{ amount: 300, recurringItemId: 'limit' }] },
      items: {
        expenses: expenses.map((amount) => ({ amount, isActual: true })),
        transfers: transfers.map(([direction, amount, { planned, pending, limit } = {}]) => ({
          direction,
          amount,
          isActual: !pending,
          recurringItemId: limit ? 'limit' : planned || pending ? 'item' : null,
        })),
      },
    } as unknown as BudgetProjection)

  it('is unchanged by a purchase covered with money moved in', () => {
    expect(remaining([100])).toBe(200)
    expect(remaining([100], [['in', 100]])).toBe(300)
  })

  it('uses up a spending limit with a transfer linked to it', () => {
    expect(remaining([], [['out', 100, { limit: true }]])).toBe(200)
  })

  it('counts money moved out unless it was planned', () => {
    expect(remaining([], [['out', 50]])).toBe(250)
    expect(remaining([], [['out', 50, { planned: true }]])).toBe(300)
    expect(remaining([], [['in', 50, { pending: true }]])).toBe(300)
  })
})
