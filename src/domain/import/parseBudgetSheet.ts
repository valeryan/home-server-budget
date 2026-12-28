/**
 * Reads a paycheck budget laid out like the Vertex42 weekly budget template:
 * an INCOME block and an EXPENSES block in column A, each with a Budget column,
 * and the day of the month a bill is due in the column after Difference.
 */

import type { ImportFrequency, ParsedBill, ParsedSheet } from '@/domain/import/types'

type Cell = unknown
type Row = Cell[]

/** Rows the template uses for its own bookkeeping. The app works these out itself. */
const BOOKKEEPING = /^(\[?transfer\]?|previous balance|total .*)$/i
const PLACEHOLDER = /^other_?\s*\d+$/i

/** Lines that are usually several purchases rather than one bill */
const FUND = /grocer|fuel|\bgas\b|din+ing|allowance|entertainment|maintenance|education/i

/** First match wins. Names on the right are the app's starter categories. */
const CATEGORY_HINTS: [RegExp, string][] = [
  [/insurance/i, 'Insurance'],
  [/hoa|house|mortgage|\brent\b|lawn|green|enviro/i, 'Housing'],
  [/\bcc\b|credit|loan|heloc|finance|overdraft/i, 'Debt'],
  [/\bcar\b/i, 'Transportation'],
  [/utilit|electric|water|fiber|internet|mobile|phone/i, 'Utilities'],
  [/hulu|disney|netflix|crunchy|music/i, 'Entertainment'],
  [/orthodont|dent|doctor|medical/i, 'Healthcare'],
  [/saving/i, 'Savings'],
]

function text(cell: Cell): string {
  return typeof cell === 'string' ? cell.trim() : ''
}

function number(cell: Cell): number | null {
  if (typeof cell === 'number') return Number.isFinite(cell) ? cell : null
  const cleaned = text(cell).replace(/[$,\s]/g, '')
  return /^-?\d+(\.\d+)?$/.test(cleaned) ? Number(cleaned) : null
}

function isoDay(year: number, month: number, day: number): string {
  const lastDay = new Date(Date.UTC(year, month, 0)).getUTCDate()
  return new Date(Date.UTC(year, month - 1, Math.min(day, lastDay))).toISOString().slice(0, 10)
}

function findPeriodStart(rows: Row[]): string | null {
  for (const row of rows) {
    const label = row.findIndex((cell) => /^period start$/i.test(text(cell)))
    if (label === -1) continue
    const date = row.slice(label + 1).find((cell) => cell instanceof Date) as Date | undefined
    return date ? date.toISOString().slice(0, 10) : null
  }
  return null
}

/**
 * Due months are sometimes written into the name: "HOA,1,4,7,10" is due in those
 * months, "Google Domain, 4-29" once a year on that date.
 */
function readName(raw: string): { name: string; months: number[]; day: number | null } {
  const yearly = raw.match(/^(.*?)[,\s]+(\d{1,2})[-/](\d{1,2})$/)
  if (yearly && +yearly[2] >= 1 && +yearly[2] <= 12 && +yearly[3] >= 1 && +yearly[3] <= 31) {
    return { name: yearly[1].trim(), months: [+yearly[2]], day: +yearly[3] }
  }
  const listed = raw.match(/^(.*?),\s*(\d{1,2}(?:\s*,\s*\d{1,2})+)$/)
  if (listed) {
    const months = listed[2].split(',').map(Number)
    if (months.every((month) => month >= 1 && month <= 12)) {
      return { name: listed[1].trim(), months, day: null }
    }
  }
  return { name: raw, months: [], day: null }
}

function isQuarterly(months: number[]): boolean {
  return (
    months.length === 4 && months.every((month, i) => i === 0 || month - months[i - 1] === 3)
  )
}

function readBill(
  itemType: 'income' | 'expense',
  rawName: string,
  amount: number | null,
  dueDay: number | null,
  today: string,
  periodStart: string | null,
): ParsedBill {
  const { name, months, day } = readName(rawName)
  const expenseMode = itemType === 'expense' && FUND.test(name) ? 'fund' : 'single'
  const [year, month] = today.split('-').map(Number)
  const paycheck = periodStart ?? today

  let frequency: ImportFrequency = 'biweekly'
  let firstDate = paycheck
  let note: string | null = null

  if (months.length === 1 && day) {
    frequency = 'annually'
    firstDate = isoDay(year, months[0], day)
  } else if (isQuarterly(months)) {
    frequency = 'quarterly'
    firstDate = isoDay(year, months[0], dueDay ?? 1)
    if (!dueDay) note = 'No due day in the sheet, so the 1st is a guess'
  } else if (dueDay) {
    frequency = 'monthly'
    firstDate = isoDay(year, month, dueDay)
    // A 31st bill must not become a 28th bill because it was imported in February
    if (dueDay > Number(firstDate.slice(8))) firstDate = isoDay(year, 1, dueDay)
    if (months.length > 0) note = `Only due in months ${months.join(', ')}. Set this one up in admin`
  } else if (itemType === 'expense' && expenseMode === 'single') {
    note = 'No due day in the sheet, so every paycheck is a guess'
  }

  if (amount === null) note = 'No amount in the sheet'
  else if (amount < 0) note = 'The sheet has a negative amount'

  return {
    itemType,
    name,
    amount: Math.max(amount ?? 0, 0),
    expenseMode,
    categoryName:
      itemType === 'income'
        ? /wage|pay\b|salary|paycheck/i.test(name)
          ? 'Regular Pay'
          : 'Other Income'
        : expenseMode === 'fund'
          ? name // A fund draws on everything in its category, so it needs its own
          : (CATEGORY_HINTS.find(([pattern]) => pattern.test(name))?.[1] ?? 'Other'),
    frequency,
    firstDate,
    include:
      amount !== null && amount > 0 && (months.length === 0 || frequency !== 'monthly'),
    note,
  }
}

/** Returns null when the tab isn't laid out like a paycheck budget. */
export function parseBudgetSheet(
  sheetName: string,
  rows: Row[],
  today = new Date().toISOString().slice(0, 10),
): ParsedSheet | null {
  const incomeRow = rows.findIndex((row) => /^income$/i.test(text(row[0])))
  const expenseRow = rows.findIndex((row) => /^expenses$/i.test(text(row[0])))
  if (incomeRow === -1 || expenseRow < incomeRow) return null

  const budgetColumn = rows[incomeRow].findIndex((cell) => /^budget$/i.test(text(cell)))
  const differenceColumn = rows[incomeRow].findIndex((cell) => /^difference$/i.test(text(cell)))
  if (budgetColumn === -1) return null

  const periodStart = findPeriodStart(rows)
  const bills: ParsedBill[] = []

  rows.forEach((row, index) => {
    if (index <= incomeRow || index === expenseRow) return
    const rawName = text(row[0])
    if (!rawName || BOOKKEEPING.test(rawName)) return

    const amount = number(row[budgetColumn])
    if (PLACEHOLDER.test(rawName) && !amount) return

    const due = differenceColumn === -1 ? null : number(row[differenceColumn + 1])
    const dueDay = due !== null && Number.isInteger(due) && due >= 1 && due <= 31 ? due : null
    const itemType = index < expenseRow ? 'income' : 'expense'
    bills.push(readBill(itemType, rawName, amount, dueDay, today, periodStart))
  })

  return { name: sheetName, periodStart, bills }
}
