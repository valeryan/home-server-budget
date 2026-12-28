import { formatCurrency } from '@/shared/formatting'

export const ACCOUNT_TYPES = [
  { label: 'Checking', value: 'checking' },
  { label: 'Savings', value: 'savings' },
  { label: 'Credit Card', value: 'credit_card' },
  { label: 'Loan or line of credit', value: 'loan' },
  { label: 'Cash', value: 'cash' },
  { label: 'Investment', value: 'investment' },
  { label: 'Other', value: 'other' },
] as const

export type AccountType = (typeof ACCOUNT_TYPES)[number]['value']

/**
 * Whether an account's balance is money owed. Balances are stored as what the account is worth,
 * so a debt is stored as a negative number and spending from any account lowers its balance.
 */
export function isDebtAccount(accountType?: string | null): boolean {
  return accountType === 'loan' || accountType === 'credit_card'
}

/** Converts a balance between how people say it ("I owe 20,000") and how it is stored. */
export function flipIfOwed(accountType: string | null | undefined, balance: number): number {
  return isDebtAccount(accountType) && balance !== 0 ? -balance : balance
}

export function formatBalance(accountType: string | null | undefined, balance: number): string {
  if (!isDebtAccount(accountType)) return formatCurrency(balance)
  return `${formatCurrency(Math.abs(balance))} ${balance > 0 ? 'credit' : 'owed'}`
}
