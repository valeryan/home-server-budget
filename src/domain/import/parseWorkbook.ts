/**
 * Turns a budget workbook into recurring bills.
 *
 * The workbook has a tab per paycheck, named for the pay date, copied from a "1st" or
 * "2nd" tab that lists the usual bills. The usual tabs say what recurs; the paycheck
 * tabs say what was really paid, which is used to point out bills that look wrong.
 */

import { type BudgetRow, type Cell, readBudgetTab } from '@/domain/import/readBudgetTab'
import type { ImportFrequency, ParsedBill, ParsedSheet } from '@/domain/import/types'
import { formatCurrency } from '@/shared/formatting'

interface Tab {
  name: string
  rows: Cell[][]
}

/** What was paid on each past pay date, newest first */
type History = { payDate: string; paid: Map<string, number> }[]

/** Recent paychecks to compare a bill with, and how many are enough to judge by */
const RECENT = 6

/** Lines that are usually several purchases rather than one bill */
const FUND = /grocer|fuel|\bgas\b|din+ing|allowance|entertainment|maintenance|education/i

const keyOf = (row: Pick<BudgetRow, 'itemType' | 'name'>) =>
  `${row.itemType}:${row.name.toLowerCase()}`

/** Pay dates come from tab names, because PERIOD START is often left unchanged when copying. */
function payDateOf(tabName: string): string | null {
  const match = tabName.trim().match(/^(\d{1,2})-(\d{1,2})-(\d{4})$/)
  if (!match) return null
  const [month, day, year] = match.slice(1).map(Number)
  const date = new Date(Date.UTC(year, month - 1, day))
  return date.getUTCMonth() === month - 1 ? date.toISOString().slice(0, 10) : null
}

function isoDay(year: number, month: number, day: number): string {
  const lastDay = new Date(Date.UTC(year, month, 0)).getUTCDate()
  return new Date(Date.UTC(year, month - 1, Math.min(day, lastDay))).toISOString().slice(0, 10)
}

function shortDate(iso: string): string {
  const [year, month, day] = iso.split('-').map(Number)
  return `${month}/${day}/${year}`
}

function isQuarterly(months: number[]): boolean {
  return months.length === 4 && months.every((m, i) => i === 0 || m - months[i - 1] === 3)
}

function toBill(
  row: BudgetRow,
  payDate: string,
  history: History,
  usual: 'everyPaycheck' | 'oncePerMonth' | null,
): ParsedBill {
  const expenseMode = row.itemType === 'expense' && FUND.test(row.name) ? 'fund' : 'single'
  const [year, month] = payDate.split('-').map(Number)
  const recent = history.slice(0, RECENT)
  const enoughHistory = recent.length === RECENT
  const paid = history.flatMap(({ payDate: date, paid: amounts }) => {
    const amount = amounts.get(keyOf(row)) ?? 0
    return amount > 0 ? { date, amount } : []
  })
  const paidRecently = recent.filter(({ paid: amounts }) => (amounts.get(keyOf(row)) ?? 0) > 0)
  const notes: string[] = []

  let frequency: ImportFrequency = 'biweekly'
  let firstDate = payDate
  let schedulable = true

  if (row.months.length === 1 || isQuarterly(row.months)) {
    frequency = row.months.length === 1 ? 'annually' : 'quarterly'
    firstDate = isoDay(year, row.months[0], row.day ?? 1)
    if (!row.day) notes.push('The sheet gives no day, so the 1st is a guess.')
  } else if (row.months.length > 1) {
    frequency = 'monthly'
    schedulable = false
    notes.push(`Only due in months ${row.months.join(', ')}. Set this one up in admin.`)
  } else if (enoughHistory && paidRecently.length >= RECENT - 1) {
    if (row.day) notes.push(`Paid in ${paidRecently.length} of the last ${RECENT} paychecks.`)
  } else if (row.day) {
    frequency = 'monthly'
    firstDate = isoDay(year, month, row.day)
    // A 31st bill must not become a 28th bill because it was imported in February
    if (row.day > Number(firstDate.slice(8))) firstDate = isoDay(year, 1, row.day)
  } else if (usual === 'oncePerMonth') {
    frequency = 'monthly'
    firstDate = paid[0]?.date ?? payDate
    notes.push('Listed for one paycheck a month. The day is a guess.')
  } else if (!usual && row.itemType === 'expense' && expenseMode === 'single') {
    notes.push('The sheet gives no due day, so every paycheck is a guess.')
  }

  let include = schedulable && row.amount !== null && row.amount > 0
  if (!row.amount) {
    notes.length = 0 // How often it happens doesn't matter yet
    const total = paidRecently.reduce((sum, { paid: p }) => sum + p.get(keyOf(row))!, 0)
    notes.push(
      total > 0
        ? `No amount in the sheet. Averaged ${formatCurrency(total / recent.length)} over the last ${recent.length} paychecks.`
        : 'No amount in the sheet.',
    )
  } else if (row.amount < 0) {
    notes.push('The sheet has a negative amount.')
  } else if (enoughHistory && paid.length === 0 && frequency !== 'annually') {
    include = false
    notes.push(
      `Never paid in ${history.length} paycheck tabs. If another account pays it, choose that account and tick it.`,
    )
  } else if (
    expenseMode === 'single' &&
    paid[0] &&
    Math.abs(paid[0].amount - row.amount) > row.amount * 0.05
  ) {
    notes.push(`Was ${formatCurrency(paid[0].amount)} on ${shortDate(paid[0].date)}.`)
  }

  return {
    itemType: row.itemType,
    name: row.name,
    amount: Math.max(row.amount ?? 0, 0),
    expenseMode,
    categoryName: row.name, // The sheet files transactions under its budget lines
    frequency,
    firstDate,
    include,
    note: notes.join(' ') || null,
  }
}

/** One row per bill. Earlier tabs win, and later ones fill in what they leave blank. */
function combine(tabs: BudgetRow[][]): BudgetRow[] {
  const rows = new Map<string, BudgetRow>()
  for (const row of tabs.flat()) {
    const known = rows.get(keyOf(row))
    if (!known) {
      rows.set(keyOf(row), { ...row })
      continue
    }
    if (!known.amount) known.amount = row.amount
    if (known.months.length === 0) known.months = row.months
    known.day ??= row.day
  }
  return [...rows.values()].sort((a, b) =>
    a.itemType === b.itemType ? a.name.localeCompare(b.name) : a.itemType === 'income' ? -1 : 1,
  )
}

/** Returns the bills to offer from each tab, best choice first. */
export function parseWorkbook(
  workbook: Tab[],
  today = new Date().toISOString().slice(0, 10),
): ParsedSheet[] {
  const tabs = workbook.flatMap(({ name, rows }) => {
    const bills = readBudgetTab(rows)
    return bills ? { name: name.trim(), rows: bills, payDate: payDateOf(name) } : []
  })

  const paychecks = tabs
    .flatMap((tab) => (tab.payDate ? { ...tab, payDate: tab.payDate } : []))
    .sort((a, b) => b.payDate.localeCompare(a.payDate))
  const history: History = paychecks
    .map(({ payDate, rows }) => ({
      payDate,
      paid: new Map(rows.map((row) => [keyOf(row), row.actual])),
    }))
    .filter(({ paid }) => [...paid.values()].some((amount) => amount > 0))
  const latestPayDate = paychecks[0]?.payDate ?? today

  const toSheet = (
    name: string,
    rows: BudgetRow[],
    payDate: string,
    usualFor: (row: BudgetRow) => Parameters<typeof toBill>[3] = () => null,
  ): ParsedSheet => ({
    name,
    bills: rows.map((row) => toBill(row, payDate, history, usualFor(row))),
  })

  const findTab = (pattern: RegExp) => tabs.find((tab) => pattern.test(tab.name))
  const first = findTab(/^1st$/i)
  const second = findTab(/^2nd$/i)
  const template = findTab(/^template$/i)

  const sheets = [
    ...paychecks.map((tab) => toSheet(tab.name, tab.rows, tab.payDate)),
    ...tabs.filter((tab) => !tab.payDate).map((tab) => toSheet(tab.name, tab.rows, latestPayDate)),
  ]
  if (!first || !second) return sheets

  const budgeted = (rows: BudgetRow[]) => new Set(rows.filter((r) => r.amount).map(keyOf))
  const inFirst = budgeted(first.rows)
  const inSecond = budgeted(second.rows)
  const usualFor = (row: BudgetRow) => {
    const listed = Number(inFirst.has(keyOf(row))) + Number(inSecond.has(keyOf(row)))
    return listed === 2 ? 'everyPaycheck' : listed === 1 ? 'oncePerMonth' : null
  }
  const sources = template ? [first, second, template] : [first, second]
  return [
    toSheet(
      `Usual bills (${sources.map((tab) => tab.name).join(' + ')})`,
      combine(sources.map((tab) => tab.rows)),
      latestPayDate,
      usualFor,
    ),
    ...sheets,
  ]
}
