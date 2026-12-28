/**
 * Reads one tab of the Vertex42 weekly budget template
 * (https://www.vertex42.com/ExcelTemplates/weekly-budget.html): an INCOME block and
 * an EXPENSES block in column A, with a Budget column beside them, and a list of
 * transactions with a Payee column.
 *
 * The template files transactions under its expense lines, so there a line is both a
 * bill and a category. The app keeps the two apart: a line only gets a category of the
 * same name when the app already has one, or when it is a spending limit.
 *
 * Only the template's own layout is relied on. The one extra is due dates: the
 * template leaves the column after Difference empty, and the user can choose to use
 * days or dates written there.
 */

import type { ImportBill, ParsedBill, ParsedSheet, SuggestedPayee } from '@/domain/import/types'

type Cell = unknown

/** Rows the template uses for its own bookkeeping. The app works these out itself. */
const BOOKKEEPING = /^(\[?transfer\]?|previous balance|total .*)$/i
/** Unused rows the template provides for one-offs */
const PLACEHOLDER = /^other_?\s*\d+$/i

/** Where a line goes until the user picks something better */
export const FALLBACK_CATEGORY = { income: 'Other Income', expense: 'Other' }

/** How transactions use a line, across every tab */
interface LineUse {
  count: number
  tabs: number
  /** Tabs with more than one transaction for it */
  repeats: number
}

export interface SheetContext {
  use: Map<string, LineUse>
  /** Names of the categories already in the app */
  categories: Record<ImportBill['itemType'], string[]>
}

const normalize = (name: string) => name.trim().toLowerCase()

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

/** A day of the month is a monthly bill, and a full date a yearly one. */
function readDue(cell: Cell, today: string): Pick<ImportBill, 'frequency' | 'date'> | null {
  const [year, month] = today.split('-').map(Number)
  if (cell instanceof Date) {
    return {
      frequency: 'annually',
      date: isoDay(year, cell.getUTCMonth() + 1, cell.getUTCDate()),
    }
  }

  const day = number(cell)
  if (day === null || !Number.isInteger(day) || day < 1 || day > 31) return null
  const date = isoDay(year, month, day)
  // A 31st bill must not become a 28th bill because it was imported in February
  return {
    frequency: 'monthly',
    date: day > Number(date.slice(8)) ? isoDay(year, 1, day) : date,
  }
}

/** Returns null when the tab isn't laid out like the template. */
export function parseBudgetSheet(
  sheetName: string,
  rows: Cell[][],
  { use, categories }: SheetContext,
  today = new Date().toISOString().slice(0, 10),
): ParsedSheet | null {
  const incomeRow = rows.findIndex((row) => /^income$/i.test(text(row[0])))
  const expenseRow = rows.findIndex((row) => /^expenses$/i.test(text(row[0])))
  if (incomeRow === -1 || expenseRow < incomeRow) return null

  const budgetColumn = rows[incomeRow].findIndex((cell) => /^budget$/i.test(text(cell)))
  const differenceColumn = rows[incomeRow].findIndex((cell) => /^difference$/i.test(text(cell)))
  if (budgetColumn === -1) return null

  const seen = new Set<string>()
  const bills = rows.flatMap((row, index): ParsedBill[] => {
    const name = text(row[0])
    if (index <= incomeRow || index === expenseRow) return []
    if (!name || BOOKKEEPING.test(name)) return []

    const itemType = index < expenseRow ? 'income' : 'expense'
    const amount = Math.max(number(row[budgetColumn]) ?? 0, 0)
    if (PLACEHOLDER.test(name) && amount === 0) return []

    const key = `${itemType}:${name.toLowerCase()}`
    if (seen.has(key)) return []
    seen.add(key)

    // Several purchases in most of the budgets that use it makes a line a spending limit
    const lineUse = use.get(normalize(name))
    const isLimit = lineUse !== undefined && lineUse.repeats * 2 >= lineUse.tabs
    const expenseMode = itemType === 'expense' && isLimit ? 'fund' : 'single'
    // A spending limit counts everything in its category, so it needs one to itself
    const hasOwnCategory =
      expenseMode === 'fund' ||
      categories[itemType].some((category) => normalize(category) === normalize(name))

    return [
      {
        itemType,
        name,
        amount,
        expenseMode,
        categoryName: hasOwnCategory ? name : FALLBACK_CATEGORY[itemType],
        frequency: 'every_budget',
        date: '',
        include: amount > 0,
        used: lineUse?.count ?? 0,
        due: differenceColumn === -1 ? null : readDue(row[differenceColumn + 1], today),
      },
    ]
  })

  return { name: sheetName.trim(), bills }
}

/** Reads the payee and category of each transaction on a tab. */
function readTransactions(rows: Cell[][]): { payee: string; category: string }[] {
  const header = rows.findIndex((row) => row.some((cell) => /^payee$/i.test(text(cell))))
  if (header === -1) return []
  const payeeColumn = rows[header].findIndex((cell) => /^payee$/i.test(text(cell)))
  const categoryColumn = rows[header].findIndex((cell) => /^category$/i.test(text(cell)))

  return rows.slice(header + 1).map((row) => ({
    payee: text(row[payeeColumn]),
    category: text(row[categoryColumn]),
  }))
}

/** Counts how the transactions on every tab use each line. */
export function countLineUse(tabs: Cell[][][]): Map<string, LineUse> {
  const use = new Map<string, LineUse>()

  for (const rows of tabs) {
    const onTab = new Map<string, number>()
    for (const { category } of readTransactions(rows)) {
      if (category) onTab.set(normalize(category), (onTab.get(normalize(category)) ?? 0) + 1)
    }
    onTab.forEach((count, line) => {
      const total = use.get(line) ?? { count: 0, tabs: 0, repeats: 0 }
      use.set(line, {
        count: total.count + count,
        tabs: total.tabs + 1,
        repeats: total.repeats + (count > 1 ? 1 : 0),
      })
    })
  }
  return use
}

/** Collects the names in the Payee column across tabs, most used first. */
export function suggestPayees(tabs: Cell[][][]): SuggestedPayee[] {
  const payees = new Map<string, { count: number; spellings: Map<string, number> }>()

  for (const rows of tabs) {
    for (const { payee: written, category } of readTransactions(rows)) {
      const name = written.replace(/\s+/g, ' ').replace(/[\s/,-]+$/, '')
      // Money moved between accounts has no payee
      if (!name || BOOKKEEPING.test(category)) continue

      const payee = payees.get(name.toLowerCase()) ?? { count: 0, spellings: new Map() }
      payee.count++
      payee.spellings.set(name, (payee.spellings.get(name) ?? 0) + 1)
      payees.set(name.toLowerCase(), payee)
    }
  }

  return [...payees.values()]
    .map(({ count, spellings }) => ({
      name: [...spellings].sort((a, b) => b[1] - a[1])[0][0],
      count,
    }))
    .sort((a, b) => b.count - a.count || a.name.localeCompare(b.name))
}
