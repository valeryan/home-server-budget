export type ImportFrequency = 'biweekly' | 'monthly' | 'quarterly' | 'annually'

/** A budget line to file transactions under, whether or not it has an amount */
export interface ImportCategory {
  itemType: 'income' | 'expense'
  name: string
}

/** One recurring bill or income line, as proposed from the spreadsheet and edited by the user */
export interface ImportBill {
  itemType: 'income' | 'expense'
  name: string
  amount: number
  expenseMode: 'single' | 'fund'
  categoryName: string
  frequency: ImportFrequency
  /** Account it is paid from or into */
  accountId: string
  /** YYYY-MM-DD: a day this occurs on. Every schedule is derived from it. */
  firstDate: string
}

/** accountId is left for the user to choose */
export interface ParsedBill extends Omit<ImportBill, 'accountId'> {
  /** Whether the row is worth importing by default */
  include: boolean
  /** What the parser had to guess, for the user to check */
  note: string | null
}

export interface ParsedSheet {
  name: string
  bills: ParsedBill[]
}
