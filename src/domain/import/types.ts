import type { DatedScheduleType, ScheduleType } from '@/domain/schedules/types'

/** One recurring bill or income line, as read from the spreadsheet and edited by the user */
export interface ImportBill {
  itemType: 'income' | 'expense'
  name: string
  amount: number
  expenseMode: 'single' | 'fund'
  categoryName: string
  frequency: ScheduleType
  /** YYYY-MM-DD: a day this occurs on, for schedules that need one */
  date: string
}

export interface ParsedBill extends ImportBill {
  /** Whether the row is worth importing by default */
  include: boolean
  /** How many transactions name this line, across every tab */
  used: number
  /** When the due column says this is due, if it says so */
  due: Pick<ImportBill, 'frequency' | 'date'> | null
}

export interface ParsedSheet {
  name: string
  bills: ParsedBill[]
}

/** Someone named in the Payee column, and how many transactions name them */
export interface SuggestedPayee {
  name: string
  count: number
}

export interface ParsedWorkbook {
  sheets: ParsedSheet[]
  payees: SuggestedPayee[]
}

export interface ImportRequest {
  /** An existing account, or one to create */
  account: { id: string } | { name: string; balance: number }
  /** How often a new budget starts, and a day one does. Null when the account has a schedule. */
  budgets: { frequency: DatedScheduleType; date: string } | null
  bills: ImportBill[]
  /** Categories to add besides the ones the bills use */
  categories: { itemType: ImportBill['itemType']; name: string }[]
  payees: string[]
}

export interface ImportResult {
  accountId: string
  created: number
  skipped: string[]
}
