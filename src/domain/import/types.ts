export type ImportFrequency = 'biweekly' | 'monthly' | 'quarterly' | 'annually'

/** One recurring bill or income line, as proposed from the spreadsheet and edited by the user */
export interface ImportBill {
  itemType: 'income' | 'expense'
  name: string
  amount: number
  expenseMode: 'single' | 'fund'
  categoryName: string
  frequency: ImportFrequency
  /** YYYY-MM-DD: a day this occurs on. Every schedule is derived from it. */
  firstDate: string
}

export interface ParsedBill extends ImportBill {
  /** Whether the row is worth importing by default */
  include: boolean
  /** What the parser had to guess, for the user to check */
  note: string | null
}

export interface ParsedSheet {
  name: string
  periodStart: string | null
  bills: ParsedBill[]
}
