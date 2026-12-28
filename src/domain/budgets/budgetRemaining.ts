import type { BudgetProjection } from '@/domain/budgets/types'

const total = (items: { amount: number }[]) => items.reduce((sum, item) => sum + item.amount, 0)

/**
 * What is left of the planned expenses. Moving money in to cover an unplanned purchase makes up
 * for it, and moving it out uses it up. Planned transfers were never part of the expenses, but
 * one linked to a spending limit uses that up.
 */
export function getBudgetRemaining({ items, plannedItems }: BudgetProjection): number {
  const spent = items.expenses.filter((item) => item.isActual)
  const planned = new Set(plannedItems.expenses.map((item) => item.recurringItemId))
  const moved = (direction: 'in' | 'out') =>
    total(
      items.transfers.filter(
        (item) =>
          item.isActual &&
          item.direction === direction &&
          (!item.recurringItemId || planned.has(item.recurringItemId)),
      ),
    )

  return total(plannedItems.expenses) - total(spent) + moved('in') - moved('out')
}
