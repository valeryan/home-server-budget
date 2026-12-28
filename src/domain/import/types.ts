/** "paycheck" is every payday; the others follow a date of their own */
export type ImportFrequency = 'paycheck' | 'monthly' | 'quarterly' | 'annually'

/** One recurring bill or income line, as read from the spreadsheet and edited by the user */
export interface ImportBill {
  itemType: 'income' | 'expense'
  name: string
  amount: number
  expenseMode: 'single' | 'fund'
  categoryName: string
  frequency: ImportFrequency
  /** YYYY-MM-DD: a day this occurs on. Not used for "paycheck". */
  date: string
}

export interface ParsedBill extends ImportBill {
  /** Whether the row is worth importing by default */
  include: boolean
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
  /** YYYY-MM-DD: any payday. Paydays repeat every two weeks from it. */
  payday: string
  bills: ImportBill[]
  /** Expense categories to add besides the ones the bills use */
  categories: string[]
  payees: string[]
}

export interface ImportResult {
  accountId: string
  created: number
  skipped: string[]
}
