import type { ImportBill, ImportRequest } from '@/domain/import/types'
import { getSchedule, getScheduleOptions, scheduleRequiresDetails } from '@/domain/schedules'

const DAY = /^\d{4}-\d{2}-\d{2}$/

/** Identifies a recurring item, so an import never adds the same one to an account twice. */
export function billKey(accountId: string, bill: { itemType: string; name: string }): string {
  return `${accountId}/${bill.itemType}:${bill.name.trim().toLowerCase()}`
}

export function isCalendarDay(value: unknown): value is string {
  if (typeof value !== 'string' || !DAY.test(value)) return false
  const date = new Date(`${value}T00:00:00.000Z`)
  return !isNaN(date.getTime()) && date.toISOString().slice(0, 10) === value
}

/** Returns what is wrong with a bill, or null when it can be saved. */
export function validateBill(bill: ImportBill): string | null {
  const name = typeof bill?.name === 'string' ? bill.name.trim() : ''
  if (!name) return 'Every line needs a name.'
  if (bill.itemType !== 'income' && bill.itemType !== 'expense') return `${name}: unknown type.`
  if (bill.expenseMode !== 'single' && bill.expenseMode !== 'fund') return `${name}: unknown kind.`
  if (!Number.isFinite(bill.amount) || bill.amount < 0) return `${name}: enter an amount.`
  if (typeof bill.categoryName !== 'string' || !bill.categoryName.trim()) {
    return `${name}: choose a category.`
  }
  if (!getSchedule(bill.frequency)) {
    return `${name}: choose how often it happens.`
  }
  if (scheduleRequiresDetails(bill.frequency) && !isCalendarDay(bill.date)) {
    return `${name}: enter a date it happens.`
  }
  return null
}

export function validateBudgetSchedule(
  budgets: NonNullable<ImportRequest['budgets']>,
): string | null {
  if (!getScheduleOptions().some(({ value }) => value === budgets.frequency)) {
    return 'Choose how often to start a new budget.'
  }
  if (scheduleRequiresDetails(budgets.frequency) && !isCalendarDay(budgets.date)) {
    return 'Enter a day a budget starts.'
  }
  return null
}
