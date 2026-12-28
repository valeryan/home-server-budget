import { settleOccurrences, SETTLE_LOOKAROUND_DAYS } from '@/domain/budgets/settleOccurrences'
import type { RecurringLink } from '@/domain/budgets/settleOccurrences'
import { calculateStartingBalance } from '@/domain/budgets/calculateStartingBalance'
import type { BudgetItem, BudgetProjection, TransferItem } from '@/domain/budgets/types'
import { addDays, getOccurrences } from '@/domain/schedules/utils'
import type { Payload } from 'payload'

type NamedRelation = { id: string; name?: string } | string | null | undefined

function getRelationId(value: NamedRelation): string | null {
  if (!value) return null
  return typeof value === 'string' ? value : value.id
}

function getRelationName(value: NamedRelation): string | null {
  if (!value || typeof value === 'string') return null
  return value.name || null
}

function getRecurringExpenseMode(value: unknown): 'single' | 'fund' {
  return value === 'fund' ? 'fund' : 'single'
}

interface ProjectionArgs {
  startDate: string
  endDate: string
  accountId: string
  budgetId?: string | null
}

export async function calculateBudgetProjection(
  payload: Payload,
  { startDate, endDate, accountId, budgetId }: ProjectionArgs,
): Promise<BudgetProjection> {
  const periodStart = new Date(startDate)
  periodStart.setUTCHours(0, 0, 0, 0)

  const periodEnd = new Date(endDate)
  periodEnd.setUTCHours(23, 59, 59, 999)

  const account = await payload.findByID({
    collection: 'accounts',
    id: accountId,
  })

  const balanceAtPeriodStart = await calculateStartingBalance(
    payload,
    accountId,
    budgetId || null,
    periodStart,
  )

  const recurringItems = await payload.find({
    collection: 'recurring-items',
    where: {
      and: [
        { isActive: { equals: true } },
        {
          or: [
            { account: { equals: accountId } },
            { fromAccount: { equals: accountId } },
            { toAccount: { equals: accountId } },
          ],
        },
      ],
    },
    depth: 1,
    limit: 1000,
  })

  // Bills are often paid a few days early or late, so look a little beyond the period
  const nearbyTransactions = await payload.find({
    collection: 'transactions',
    where: {
      and: [
        {
          date: {
            greater_than_equal: addDays(periodStart, -SETTLE_LOOKAROUND_DAYS).toISOString(),
          },
        },
        { date: { less_than_equal: addDays(periodEnd, SETTLE_LOOKAROUND_DAYS).toISOString() } },
        {
          or: [
            { account: { equals: accountId } },
            { 'transferDetails.toAccount': { equals: accountId } },
          ],
        },
      ],
    },
    depth: 1,
    limit: 1000,
  })

  const transactions = nearbyTransactions.docs.filter((transaction) => {
    const date = new Date(transaction.date)
    return date >= periodStart && date <= periodEnd
  })

  // Transactions entered against a planned item, which know the due date they were for
  const recordedItems = await payload.find({
    collection: 'budget-items',
    where: {
      and: [
        { isActualized: { equals: true } },
        {
          or: [
            { transaction: { in: nearbyTransactions.docs.map((transaction) => transaction.id) } },
            ...(budgetId ? [{ budget: { equals: budgetId } }] : []),
          ],
        },
      ],
    },
    depth: 0,
    limit: 1000,
  })

  const recordedByTransaction = new Map<string, string>()
  const links: RecurringLink[] = []

  recordedItems.docs.forEach(({ recurringItem, transaction, dueDate }) => {
    const recurringItemId = getRelationId(recurringItem)
    if (!recurringItemId) return

    const transactionId = getRelationId(transaction)
    if (transactionId) recordedByTransaction.set(transactionId, recurringItemId)
    links.push({ recurringItemId, date: new Date(dueDate) })
  })

  nearbyTransactions.docs.forEach(({ id, date, matchedRecurringItem }) => {
    const recurringItemId = getRelationId(matchedRecurringItem)
    if (recurringItemId && !recordedByTransaction.has(id)) {
      links.push({ recurringItemId, date: new Date(date) })
    }
  })

  let income = 0
  let expenses = 0
  let incomeCount = 0
  let expenseCount = 0
  let transferInCount = 0
  let transferOutCount = 0

  const incomeItems: BudgetItem[] = []
  const expenseItems: BudgetItem[] = []
  const transferItems: TransferItem[] = []
  const plannedIncomeItems: BudgetItem[] = []
  const plannedExpenseItems: BudgetItem[] = []
  const plannedTransferItems: TransferItem[] = []

  transactions.forEach((transaction) => {
    const transactionAccountId = getRelationId(transaction.account)
    const matchedRecurringItemId = getRelationId(transaction.matchedRecurringItem)

    if (transaction.type === 'income') {
      income += transaction.amount
      incomeCount++
      incomeItems.push({
        id: transaction.id,
        name: transaction.description || 'Income',
        amount: transaction.amount,
        categoryId: getRelationId(transaction.incomeDetails?.category),
        categoryName: getRelationName(transaction.incomeDetails?.category),
        payeeId: getRelationId(transaction.incomeDetails?.payee),
        payeeName: getRelationName(transaction.incomeDetails?.payee),
        dueDate: transaction.date,
        isActual: true,
        recurringItemId: matchedRecurringItemId,
        recurringMode: null,
      })
    } else if (transaction.type === 'expense') {
      expenses += transaction.amount
      expenseCount++
      expenseItems.push({
        id: transaction.id,
        name: transaction.description || 'Expense',
        amount: transaction.amount,
        categoryId: getRelationId(transaction.expenseDetails?.category),
        categoryName: getRelationName(transaction.expenseDetails?.category),
        payeeId: getRelationId(transaction.expenseDetails?.payee),
        payeeName: getRelationName(transaction.expenseDetails?.payee),
        dueDate: transaction.date,
        isActual: true,
        recurringItemId: matchedRecurringItemId,
        recurringMode: null,
      })
    } else if (transaction.type === 'transfer') {
      const toAccountId = getRelationId(transaction.transferDetails?.toAccount)

      if (transactionAccountId === accountId) {
        expenses += transaction.amount
        transferOutCount++
        transferItems.push({
          id: transaction.id,
          name: transaction.description || 'Transfer Out',
          amount: transaction.amount,
          direction: 'out',
          otherAccountId: toAccountId,
          otherAccountName: getRelationName(transaction.transferDetails?.toAccount),
          dueDate: transaction.date,
          isActual: true,
          recurringItemId: matchedRecurringItemId,
        })
      }

      if (toAccountId === accountId) {
        income += transaction.amount
        transferInCount++
        transferItems.push({
          id: transaction.id,
          name: transaction.description || 'Transfer In',
          amount: transaction.amount,
          direction: 'in',
          otherAccountId: transactionAccountId,
          otherAccountName: getRelationName(transaction.account),
          dueDate: transaction.date,
          isActual: true,
          recurringItemId: matchedRecurringItemId,
        })
      }
    }
  })

  recurringItems.docs.forEach((item) => {
    const occurrences = settleOccurrences({
      occurrences: (start, end) =>
        getOccurrences(item.scheduleType, item as unknown as Record<string, unknown>, start, end),
      hasOwnDates: item.scheduleType !== 'every_budget',
      dates: links.filter((link) => link.recurringItemId === item.id).map((link) => link.date),
      periodStart,
      periodEnd,
    })

    occurrences.forEach(({ date, settled }) => {
      const dueDate = date.toISOString()
      const id = `${item.id}:${dueDate.slice(0, 10)}`

      if (item.itemType === 'income') {
        const plannedItem: BudgetItem = {
          id,
          name: item.name,
          amount: item.amount,
          categoryId: getRelationId(item.incomeCategory),
          categoryName: getRelationName(item.incomeCategory),
          payeeId: getRelationId(item.payee),
          payeeName: getRelationName(item.payee),
          dueDate,
          isActual: false,
          recurringItemId: item.id,
          recurringMode: 'single',
        }

        plannedIncomeItems.push(plannedItem)

        if (settled) return

        income += item.amount
        incomeCount++
        incomeItems.push(plannedItem)
        return
      }

      if (item.itemType === 'expense') {
        const recurringMode = getRecurringExpenseMode(
          (item as unknown as { expenseMode?: unknown }).expenseMode,
        )
        const plannedItem: BudgetItem = {
          id,
          name: item.name,
          amount: item.amount,
          categoryId: getRelationId(item.expenseCategory),
          categoryName: getRelationName(item.expenseCategory),
          payeeId: getRelationId(item.payee),
          payeeName: getRelationName(item.payee),
          dueDate,
          isActual: false,
          recurringItemId: item.id,
          recurringMode,
        }

        plannedExpenseItems.push(plannedItem)

        if (recurringMode === 'fund') {
          // Counted per category below, once actual spending is known
          return
        }

        if (settled) return

        expenses += item.amount
        expenseCount++
        expenseItems.push(plannedItem)
        return
      }

      const fromAccountId = getRelationId(item.fromAccount)
      const toAccountId = getRelationId(item.toAccount)

      if (fromAccountId === accountId) {
        const plannedTransfer: TransferItem = {
          id,
          name: item.name,
          amount: item.amount,
          direction: 'out',
          otherAccountId: toAccountId,
          otherAccountName: getRelationName(item.toAccount),
          dueDate,
          isActual: false,
          recurringItemId: item.id,
        }

        plannedTransferItems.push(plannedTransfer)

        if (!settled) {
          expenses += item.amount
          transferOutCount++
          transferItems.push(plannedTransfer)
        }
      }

      if (toAccountId === accountId) {
        const plannedTransfer: TransferItem = {
          id,
          name: item.name,
          amount: item.amount,
          direction: 'in',
          otherAccountId: fromAccountId,
          otherAccountName: getRelationName(item.fromAccount),
          dueDate,
          isActual: false,
          recurringItemId: item.id,
        }

        plannedTransferItems.push(plannedTransfer)

        if (!settled) {
          income += item.amount
          transferInCount++
          transferItems.push(plannedTransfer)
        }
      }
    })
  })

  // A fund reserves money for a category. Spending from it is already counted as
  // actual expenses, so only the unspent part is added. Overspending adds nothing.
  const fundItems = plannedExpenseItems.filter((item) => item.recurringMode === 'fund')
  const fundIds = new Set(fundItems.map((item) => item.recurringItemId))

  // An expense or a transfer out can be linked to a fund, whatever its own category is
  const actualItems = [
    ...expenseItems,
    ...transferItems.filter((item) => item.direction === 'out'),
  ].filter((item) => item.isActual)
  actualItems.forEach((item) => {
    const fund = fundItems.find((fundItem) => fundItem.recurringItemId === item.recurringItemId)
    if (!item.recurringItemId || !fund) return
    item.categoryId = fund.categoryId
    item.categoryName = fund.categoryName
  })

  const fundTotals = new Map<string | null, number>()

  fundItems.forEach((item) => {
    fundTotals.set(item.categoryId, (fundTotals.get(item.categoryId) ?? 0) + item.amount)
  })

  fundTotals.forEach((total, categoryId) => {
    const spent = actualItems
      .filter((item) => {
        if (!categoryId || item.categoryId !== categoryId) return false
        // Transactions that pay a specific recurring bill don't draw from the fund
        const billId = item.recurringItemId || recordedByTransaction.get(item.id)
        return !billId || fundIds.has(billId)
      })
      .reduce((sum, item) => sum + item.amount, 0)

    if (spent < total) {
      expenses += total - spent
      expenseCount++
    }
  })

  return {
    accountType: account.accountType,
    startingBalance: balanceAtPeriodStart,
    currentAccountBalance: account.currentBalance || 0,
    income,
    expenses,
    projectedBalance: balanceAtPeriodStart + income - expenses,
    incomeCount,
    expenseCount,
    transferInCount,
    transferOutCount,
    items: {
      income: incomeItems,
      expenses: expenseItems,
      transfers: transferItems,
    },
    plannedItems: {
      income: plannedIncomeItems,
      expenses: plannedExpenseItems,
      transfers: plannedTransferItems,
    },
  }
}
