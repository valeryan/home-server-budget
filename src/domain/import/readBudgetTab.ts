/**
 * Reads one tab laid out like the Vertex42 weekly budget template: an INCOME block
 * and an EXPENSES block in column A, each with Budget and Actual columns, and when a
 * bill is due in the column after Difference.
 */

export type Cell = unknown

export interface BudgetRow {
  itemType: 'income' | 'expense'
  name: string
  amount: number | null
  actual: number
  /** Day of the month it is due */
  day: number | null
  /** Months it is due in, when it isn't due in all of them */
  months: number[]
}

/** Rows the template uses for its own bookkeeping. The app works these out itself. */
const BOOKKEEPING = /^(\[?transfer\]?|previous balance|total .*)$/i
const PLACEHOLDER = /^other_?\s*\d+$/i

const MONTHS = [
  'january|jan',
  'february|feb',
  'march|mar',
  'april|apr',
  'may',
  'june|jun',
  'july|jul',
  'august|aug',
  'september|sept|sep',
  'october|oct',
  'november|nov',
  'december|dec',
]

const isMonth = (value: number) => value >= 1 && value <= 12
const isDay = (value: number) => Number.isInteger(value) && value >= 1 && value <= 31

function text(cell: Cell): string {
  return typeof cell === 'string' ? cell.trim() : ''
}

function number(cell: Cell): number | null {
  if (typeof cell === 'number') return Number.isFinite(cell) ? cell : null
  const cleaned = text(cell).replace(/[$,\s]/g, '')
  return /^-?\d+(\.\d+)?$/.test(cleaned) ? Number(cleaned) : null
}

/**
 * Bills that aren't monthly have their dates written into the name: "HOA, 1,4,7,10"
 * is due in those months, "Domain, 4-29" on that date, and "Property Taxes, May" or
 * "VPN 4-2026" in that month.
 */
function readName(raw: string): Pick<BudgetRow, 'name' | 'months' | 'day'> {
  const numbered = raw.match(/^(.*?)[,\s]+(\d{1,2})[-/](\d{1,2}|\d{4})$/)
  if (numbered && isMonth(+numbered[2])) {
    const day = +numbered[3]
    if (isDay(day)) return { name: numbered[1], months: [+numbered[2]], day }
    if (numbered[3].length === 4) return { name: numbered[1], months: [+numbered[2]], day: null }
  }

  const listed = raw.match(/^(.*?)\s*,\s*(\d{1,2}(?:\s*,\s*\d{1,2})+)$/)
  if (listed) {
    const months = listed[2].split(',').map(Number)
    if (months.every(isMonth)) return { name: listed[1], months, day: null }
  }

  const named = raw.match(/^(.*?)\s*,\s*([a-z]+)$/i)
  const month = named ? MONTHS.findIndex((m) => new RegExp(`^(${m})$`, 'i').test(named[2])) : -1
  if (named && month !== -1) return { name: named[1], months: [month + 1], day: null }

  return { name: raw, months: [], day: null }
}

/** Returns null when the tab isn't laid out like a paycheck budget. */
export function readBudgetTab(rows: Cell[][]): BudgetRow[] | null {
  const incomeRow = rows.findIndex((row) => /^income$/i.test(text(row[0])))
  const expenseRow = rows.findIndex((row) => /^expenses$/i.test(text(row[0])))
  if (incomeRow === -1 || expenseRow < incomeRow) return null

  const column = (title: RegExp) => rows[incomeRow].findIndex((cell) => title.test(text(cell)))
  const budget = column(/^budget$/i)
  const actual = column(/^actual$/i)
  const difference = column(/^difference$/i)
  if (budget === -1) return null

  return rows.flatMap((row, index) => {
    const rawName = text(row[0])
    if (index <= incomeRow || index === expenseRow) return []
    if (!rawName || BOOKKEEPING.test(rawName) || PLACEHOLDER.test(rawName)) return []

    const bill = readName(rawName)
    const due = difference === -1 ? null : row[difference + 1]
    if (due instanceof Date) {
      // A full date marks something that comes round once a year
      bill.months = [due.getUTCMonth() + 1]
      bill.day = due.getUTCDate()
    } else if (bill.day === null) {
      const day = number(due)
      if (day !== null && isDay(day)) bill.day = day
    }

    return {
      ...bill,
      itemType: index < expenseRow ? ('income' as const) : ('expense' as const),
      amount: number(row[budget]),
      actual: (actual === -1 ? null : number(row[actual])) ?? 0,
    }
  })
}
