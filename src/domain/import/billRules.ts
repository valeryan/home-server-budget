import type { ImportBill } from '@/domain/import/types'

const DAY = /^\d{4}-\d{2}-\d{2}$/

/** Identifies a recurring item, so an import never adds the same one to an account twice. */
export function billKey(accountId: string, bill: { itemType: string; name: string }): string {
  return `${accountId}/${bill.itemType}:${bill.name.trim().toLowerCase()}`
}

/** Returns what is wrong with a bill, or null when it can be saved. */
export function validateBill(bill: ImportBill): string | null {
  const name = typeof bill?.name === 'string' ? bill.name.trim() : ''
  if (!name) return 'Every bill needs a name.'
  if (bill.itemType !== 'income' && bill.itemType !== 'expense') return `${name}: unknown type.`
  if (bill.expenseMode !== 'single' && bill.expenseMode !== 'fund') return `${name}: unknown kind.`
  if (typeof bill.accountId !== 'string' || !bill.accountId) return `${name}: choose an account.`
  if (!Number.isFinite(bill.amount) || bill.amount < 0) return `${name}: enter an amount.`
  if (typeof bill.categoryName !== 'string' || !bill.categoryName.trim()) {
    return `${name}: choose a category.`
  }
  const date = DAY.test(bill.firstDate) ? new Date(`${bill.firstDate}T00:00:00.000Z`) : null
  if (!date || isNaN(date.getTime()) || date.toISOString().slice(0, 10) !== bill.firstDate) {
    return `${name}: enter a valid date.`
  }
  if (!['biweekly', 'monthly', 'quarterly', 'annually'].includes(bill.frequency)) {
    return `${name}: choose how often it happens.`
  }
  return null
}
