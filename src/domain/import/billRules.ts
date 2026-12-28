import type { ImportBill, ImportRequest } from '@/domain/import/types'
import { getSchedule, scheduleRequiresDetails, type DatedScheduleType } from '@/domain/schedules'

/** The schedules someone can be paid on */
export const PAY_FREQUENCIES: DatedScheduleType[] = [
  'weekly',
  'biweekly',
  'bimonthly_1_15',
  'bimonthly_15_last',
  'monthly',
]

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

export function validatePay(pay: NonNullable<ImportRequest['pay']>): string | null {
  if (!PAY_FREQUENCIES.includes(pay.frequency)) return 'Choose how often pay comes.'
  if (scheduleRequiresDetails(pay.frequency) && !isCalendarDay(pay.date)) return 'Enter a payday.'
  return null
}
