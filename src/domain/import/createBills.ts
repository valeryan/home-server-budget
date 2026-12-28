import { billKey, validateBill } from '@/domain/import/billRules'
import type { ImportBill, ImportCategory } from '@/domain/import/types'
import type { RecurringItem } from '@/payload-types'
import type { Payload } from 'payload'

/** Turns "this happens every … on this date" into the fields each schedule type stores. */
export function scheduleFields(
  bill: Pick<ImportBill, 'frequency' | 'firstDate'>,
): Pick<RecurringItem, 'scheduleType' | 'anchorDate' | 'dayOfWeek' | 'dayOfMonth' | 'month'> {
  const date = new Date(`${bill.firstDate}T00:00:00.000Z`)
  const day = date.getUTCDate()
  const dayOfMonth = (day === 31 ? 'last' : String(day)) as RecurringItem['dayOfMonth']

  switch (bill.frequency) {
    case 'biweekly':
      return {
        scheduleType: 'biweekly',
        anchorDate: date.toISOString(),
        dayOfWeek: String(date.getUTCDay()) as RecurringItem['dayOfWeek'],
      }
    case 'monthly':
      return { scheduleType: 'monthly', dayOfMonth }
    case 'quarterly':
      return { scheduleType: 'quarterly', anchorDate: date.toISOString() }
    case 'annually':
      return {
        scheduleType: 'annually',
        month: String(date.getUTCMonth() + 1) as RecurringItem['month'],
        dayOfMonth,
      }
  }
}

export async function createBills(
  payload: Payload,
  bills: ImportBill[],
  extraCategories: ImportCategory[] = [],
): Promise<{ created: number; skipped: string[] }> {
  const problem = bills.map(validateBill).find(Boolean)
  if (problem) throw new Error(problem)
  if (!extraCategories.every(isCategory)) throw new Error('Every category needs a name.')

  // Fails before anything is saved when an account doesn't exist
  for (const id of new Set(bills.map((bill) => bill.accountId))) {
    await payload.findByID({ collection: 'accounts', id, depth: 0 })
  }

  const existing = await payload.find({
    collection: 'recurring-items',
    depth: 0,
    pagination: false,
  })
  const seen = new Set(existing.docs.map((item) => billKey(String(item.account), item)))
  const skipped: string[] = []
  let created = 0

  const categories = {
    income: await loadCategories(payload, 'income-categories'),
    expense: await loadCategories(payload, 'expense-categories'),
  }

  for (const bill of bills) {
    const key = billKey(bill.accountId, bill)
    if (seen.has(key)) {
      skipped.push(bill.name.trim())
      continue
    }
    seen.add(key)

    const category = await categories[bill.itemType](bill.categoryName)
    await payload.create({
      collection: 'recurring-items',
      data: {
        itemType: bill.itemType,
        name: bill.name.trim(),
        amount: bill.amount,
        account: bill.accountId,
        isActive: true,
        ...(bill.itemType === 'income'
          ? { incomeCategory: category }
          : { expenseCategory: category, expenseMode: bill.expenseMode }),
        ...scheduleFields(bill),
      },
    })
    created++
  }

  for (const { itemType, name } of extraCategories) {
    await categories[itemType](name)
  }

  return { created, skipped }
}

function isCategory(category: ImportCategory): boolean {
  return (
    (category?.itemType === 'income' || category?.itemType === 'expense') &&
    typeof category.name === 'string' &&
    category.name.trim() !== ''
  )
}

async function loadCategories(
  payload: Payload,
  collection: 'income-categories' | 'expense-categories',
) {
  const { docs } = await payload.find({ collection, depth: 0, pagination: false })
  const ids = new Map(docs.map((doc) => [doc.name.trim().toLowerCase(), doc.id]))

  return async (name: string): Promise<string> => {
    const key = name.trim().toLowerCase()
    const existing = ids.get(key)
    if (existing) return existing

    const created = await payload.create({ collection, data: { name: name.trim() } })
    ids.set(key, created.id)
    return created.id
  }
}
