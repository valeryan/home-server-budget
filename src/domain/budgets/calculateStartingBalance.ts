import { calculateBudgetProjection } from '@/domain/budgets/calculateProjection'
import type { Payload } from 'payload'

export async function calculateStartingBalance(
  payload: Payload,
  accountId: string,
  budgetId: string | null,
  periodStart: Date,
): Promise<number> {
  const account = await payload.findByID({
    collection: 'accounts',
    id: accountId,
  })

  // An active or closed budget starts from the real ledger. A planned one starts from where
  // the budget before it is heading, unless that one is over and the ledger already says.
  if (budgetId) {
    const currentBudget = await payload.findByID({ collection: 'budgets', id: budgetId })

    if (currentBudget.status === 'planning') {
      const { docs } = await payload.find({
        collection: 'budgets',
        where: {
          and: [
            { account: { equals: accountId } },
            { endDate: { less_than: currentBudget.startDate } },
          ],
        },
        sort: '-endDate',
        limit: 1,
      })
      const previous = docs[0]

      if (previous && previous.status !== 'closed') {
        const { projectedBalance } = await calculateBudgetProjection(payload, {
          accountId,
          budgetId: previous.id,
          startDate: previous.startDate,
          endDate: previous.endDate,
        })
        return projectedBalance
      }
    }
  }

  // The account's starting balance plus every transaction before the period
  const transactionsBeforePeriod = await payload.find({
    collection: 'transactions',
    where: {
      and: [
        {
          date: {
            less_than: periodStart.toISOString(),
          },
        },
        {
          or: [
            {
              account: {
                equals: accountId,
              },
            },
            {
              'transferDetails.toAccount': {
                equals: accountId,
              },
            },
          ],
        },
      ],
    },
    sort: 'date',
    limit: 10000,
  })

  let balance = typeof account.startingBalance === 'number' ? account.startingBalance : 0

  transactionsBeforePeriod.docs.forEach((txn) => {
    const txnAccountId = typeof txn.account === 'string' ? txn.account : txn.account?.id

    if (txn.type === 'income') {
      balance += txn.amount
    } else if (txn.type === 'expense') {
      balance -= txn.amount
    } else if (txn.type === 'transfer') {
      const toAccountId =
        typeof txn.transferDetails?.toAccount === 'object' && txn.transferDetails?.toAccount
          ? txn.transferDetails.toAccount.id
          : txn.transferDetails?.toAccount

      if (txnAccountId === accountId) {
        balance -= txn.amount
      }
      if (typeof toAccountId === 'string' && toAccountId === accountId) {
        balance += txn.amount
      }
    }
  })

  return balance
}
