import { billKey, validateBill } from '@/domain/import/billRules'
import type { ImportBill } from '@/domain/import/types'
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

/** Keys of the recurring items an account already has, so an import never adds one twice. */
export async function existingBillKeys(payload: Payload, accountId: string): Promise<Set<string>> {
  const { docs } = await payload.find({
    collection: 'recurring-items',
    where: { account: { equals: accountId } },
    depth: 0,
    pagination: false,
  })
  return new Set(docs.map(billKey))
}

export async function createBills(
  payload: Payload,
  accountId: string,
  bills: ImportBill[],
): Promise<{ created: number; skipped: string[] }> {
  const problem = bills.map(validateBill).find(Boolean)
  if (problem) throw new Error(problem)

  await payload.findByID({ collection: 'accounts', id: accountId, depth: 0 })

  const seen = await existingBillKeys(payload, accountId)
  const skipped: string[] = []
  let created = 0

  const categories = {
    income: await loadCategories(payload, 'income-categories'),
    expense: await loadCategories(payload, 'expense-categories'),
  }

  for (const bill of bills) {
    const key = billKey(bill)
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
        account: accountId,
        isActive: true,
        ...(bill.itemType === 'income'
          ? { incomeCategory: category }
          : { expenseCategory: category, expenseMode: bill.expenseMode }),
        ...scheduleFields(bill),
      },
    })
    created++
  }

  return { created, skipped }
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
