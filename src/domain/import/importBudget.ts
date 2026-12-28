/**
 * Saves a reviewed spreadsheet import: the account, its budget schedule, the recurring
 * items, their categories and the payees. Anything that already exists is reused or skipped, so
 * running an import again, or after a failure part way, is safe.
 */

import { billKey, validateBill, validateBudgetSchedule } from '@/domain/import/billRules'
import type { ImportRequest, ImportResult } from '@/domain/import/types'
import type { ScheduleType } from '@/domain/schedules'
import type { RecurringItem } from '@/payload-types'
import type { Payload } from 'payload'

/** Turns "this happens every … on this date" into the fields each schedule type stores. */
function scheduleFields<T extends ScheduleType>(scheduleType: T, day: string) {
  const date = new Date(`${day}T00:00:00.000Z`)
  const anchorDate = () => date.toISOString()
  const dayOfWeek = String(date.getUTCDay()) as RecurringItem['dayOfWeek']
  const dayOfMonth = (
    date.getUTCDate() === 31 ? 'last' : String(date.getUTCDate())
  ) as RecurringItem['dayOfMonth']
  const month = String(date.getUTCMonth() + 1) as RecurringItem['month']

  switch (scheduleType as ScheduleType) {
    case 'weekly':
      return { scheduleType, dayOfWeek }
    case 'monthly':
      return { scheduleType, dayOfMonth }
    case 'biweekly':
    case 'quarterly':
    case 'semiannually':
      return { scheduleType, anchorDate: anchorDate() }
    case 'annually':
      return { scheduleType, month, dayOfMonth }
    case 'every_budget':
    case 'bimonthly_1_15':
    case 'bimonthly_15_last':
      return { scheduleType }
  }
}

const isNameList = (names: unknown) =>
  Array.isArray(names) && names.every((name) => typeof name === 'string' && name.trim())

function findProblem({
  account,
  budgets,
  bills,
  categories,
  payees,
}: ImportRequest): string | null {
  if (!Array.isArray(bills) || bills.length === 0) return 'Choose at least one line to add.'
  if (
    !Array.isArray(categories) ||
    !isNameList(categories.map((category) => category?.name)) ||
    !categories.every(({ itemType }) => itemType === 'income' || itemType === 'expense')
  ) {
    return 'Every category needs a name.'
  }
  if (!isNameList(payees)) return 'Every payee needs a name.'
  if (!account || typeof account !== 'object') return 'Choose an account.'
  if ('id' in account) {
    if (typeof account.id !== 'string' || !account.id) return 'Choose an account.'
  } else {
    if (typeof account.name !== 'string' || !account.name.trim()) return 'Name the account.'
    if (!Number.isFinite(account.balance)) return 'Enter the account balance.'
  }
  if (budgets) {
    const problem = validateBudgetSchedule(budgets)
    if (problem) return problem
  }
  return bills.map(validateBill).find(Boolean) ?? null
}

export async function importBudget(
  payload: Payload,
  request: ImportRequest,
): Promise<ImportResult> {
  const problem = findProblem(request)
  if (problem) throw new Error(problem)

  const { budgets, bills } = request
  // Without a schedule the account has no budget to show the imported items in
  const existingId = 'id' in request.account ? request.account.id : null
  if (!budgets && !(existingId && (await hasBudgetSchedule(payload, existingId)))) {
    throw new Error('Choose how often to start a new budget.')
  }
  const accountId = await resolveAccount(payload, request.account)

  const existing = await payload.find({
    collection: 'recurring-items',
    where: { account: { equals: accountId } },
    depth: 0,
    pagination: false,
  })
  const seen = new Set(existing.docs.map((item) => billKey(accountId, item)))
  const skipped: string[] = []
  let created = 0

  const categories = {
    income: await loadNames(payload, 'income-categories'),
    expense: await loadNames(payload, 'expense-categories'),
  }
  const payees = await loadNames(payload, 'payees')
  for (const name of request.payees) await payees.findOrCreate(name)

  for (const bill of bills) {
    const key = billKey(accountId, bill)
    if (seen.has(key)) {
      skipped.push(bill.name.trim())
      continue
    }
    seen.add(key)

    const category = await categories[bill.itemType].findOrCreate(bill.categoryName)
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
        // Spending limits cover many payees
        payee: bill.expenseMode === 'fund' ? null : payees.find(bill.name),
        ...scheduleFields(bill.frequency, bill.date),
      },
    })
    created++
  }

  for (const { itemType, name } of request.categories) {
    await categories[itemType].findOrCreate(name)
  }

  if (budgets && !(await hasBudgetSchedule(payload, accountId))) {
    await payload.create({
      collection: 'budget-schedules',
      data: {
        name: 'Budgets',
        account: accountId,
        isActive: true,
        ...scheduleFields(budgets.frequency, budgets.date),
      },
    })
  }
  await completeSetup(payload)

  return { accountId, created, skipped }
}

async function resolveAccount(
  payload: Payload,
  account: ImportRequest['account'],
): Promise<string> {
  if ('id' in account) {
    return (await payload.findByID({ collection: 'accounts', id: account.id, depth: 0 })).id
  }

  const { docs } = await payload.find({ collection: 'accounts', depth: 0, pagination: false })
  const name = account.name.trim()
  const match = docs.find((doc) => doc.name.trim().toLowerCase() === name.toLowerCase())
  if (match) return match.id

  const created = await payload.create({
    collection: 'accounts',
    data: {
      name,
      accountType: 'checking',
      accountSource: 'manual',
      startingBalance: account.balance,
      currentBalance: account.balance,
      isDefault: !docs.some((doc) => doc.isDefault),
    } as never, // Interest schedule fields are only required when the account has interest
  })
  return created.id
}

async function hasBudgetSchedule(payload: Payload, accountId: string): Promise<boolean> {
  const { totalDocs } = await payload.find({
    collection: 'budget-schedules',
    where: { account: { equals: accountId } },
    limit: 1,
  })
  return totalDocs > 0
}

async function completeSetup(payload: Payload) {
  const { docs } = await payload.find({ collection: 'app-settings', limit: 1 })
  const data = { wizardComplete: true }
  if (docs[0]) await payload.update({ collection: 'app-settings', id: docs[0].id, data })
  else await payload.create({ collection: 'app-settings', data })
}

async function loadNames(
  payload: Payload,
  collection: 'income-categories' | 'expense-categories' | 'payees',
) {
  const { docs } = await payload.find({ collection, depth: 0, pagination: false })
  const ids = new Map(docs.map((doc) => [doc.name.trim().toLowerCase(), doc.id]))
  const find = (name: string) => ids.get(name.trim().toLowerCase()) ?? null

  return {
    find,
    async findOrCreate(name: string): Promise<string> {
      const existing = find(name)
      if (existing) return existing

      const created = await payload.create({ collection, data: { name: name.trim() } })
      ids.set(name.trim().toLowerCase(), created.id)
      return created.id
    },
  }
}
