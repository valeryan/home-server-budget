'use client'

import { billKey, validateBill } from '@/domain/import/billRules'
import type { ImportFrequency, ParsedBill, ParsedSheet } from '@/domain/import/types'
import { formatCurrency } from '@/shared/formatting'
import Link from 'next/link'
import { useState } from 'react'
import controls from '../../_components/styles.module.scss'
import styles from './styles.module.scss'

interface ImportBillsProps {
  accounts: { id: string; name: string }[]
  defaultAccountId: string
  incomeCategories: string[]
  expenseCategories: string[]
  /** "accountId/billKey" of every recurring item already in the app */
  existing: string[]
}

const FREQUENCIES: [ImportFrequency, string][] = [
  ['biweekly', 'Every 2 weeks'],
  ['monthly', 'Monthly'],
  ['quarterly', 'Every 3 months'],
  ['annually', 'Yearly'],
]

/** The newest pay period is the best picture of today's bills. */
function newestSheet(sheets: ParsedSheet[]): number {
  return sheets.reduce(
    (best, sheet, i) => ((sheet.periodStart ?? '') > (sheets[best].periodStart ?? '') ? i : best),
    0,
  )
}

async function readError(response: Response): Promise<string> {
  const body = await response.json().catch(() => null)
  return body?.error ?? 'Something went wrong. Please try again.'
}

export function ImportBills({
  accounts,
  defaultAccountId,
  incomeCategories,
  expenseCategories,
  existing,
}: ImportBillsProps) {
  const [accountId, setAccountId] = useState(defaultAccountId)
  const [sheets, setSheets] = useState<ParsedSheet[]>([])
  const [sheetIndex, setSheetIndex] = useState(0)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [result, setResult] = useState<{ created: number; skipped: string[] } | null>(null)

  const existingKeys = new Set(existing)
  const alreadyAdded = (bill: ParsedBill) => existingKeys.has(`${accountId}/${billKey(bill)}`)

  const sheet = sheets[sheetIndex]
  const selected = sheet?.bills.filter((bill) => bill.include && !alreadyAdded(bill)) ?? []

  const upload = async (file: File) => {
    setBusy(true)
    setError(null)
    setSheets([])
    try {
      const body = new FormData()
      body.set('file', file)
      const response = await fetch('/api/frontend/import/sheet', { method: 'POST', body })
      if (!response.ok) throw new Error(await readError(response))
      const parsed = ((await response.json()) as { sheets: ParsedSheet[] }).sheets
      setSheets(parsed)
      setSheetIndex(newestSheet(parsed))
    } catch (uploadError) {
      setError(uploadError instanceof Error ? uploadError.message : 'The upload failed.')
    } finally {
      setBusy(false)
    }
  }

  const save = async () => {
    const problem = selected.map(validateBill).find(Boolean)
    if (problem) {
      setError(problem)
      return
    }
    setBusy(true)
    setError(null)
    try {
      const response = await fetch('/api/frontend/import/bills', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ accountId, bills: selected }),
      })
      if (!response.ok) throw new Error(await readError(response))
      setResult(await response.json())
    } catch (saveError) {
      setError(saveError instanceof Error ? saveError.message : 'The import failed.')
    } finally {
      setBusy(false)
    }
  }

  const change = (index: number, update: Partial<ParsedBill>) =>
    setSheets((current) =>
      current.map((item, i) =>
        i === sheetIndex
          ? {
              ...item,
              bills: item.bills.map((bill, b) => (b === index ? { ...bill, ...update } : bill)),
            }
          : item,
      ),
    )

  if (result) {
    return (
      <section className={styles.panel} role="status">
        <h2 className="budget-section-title">
          Added {result.created} {result.created === 1 ? 'item' : 'items'}
        </h2>
        {result.skipped.length > 0 && (
          <p className={controls.meta}>Already there, so skipped: {result.skipped.join(', ')}.</p>
        )}
        <div className={controls.actions}>
          <Link className="budget-button" href={`/?account=${accountId}`}>
            See the budget
          </Link>
          <Link className="budget-button-secondary" href="/admin/collections/recurring-items">
            Edit recurring items
          </Link>
        </div>
      </section>
    )
  }

  const renderGroup = (itemType: 'income' | 'expense', title: string) => {
    const rows = sheet.bills
      .map((bill, index) => ({ bill, index }))
      .filter(({ bill }) => bill.itemType === itemType)
    if (rows.length === 0) return null

    return (
      <section className={styles.panel}>
        <h2 className="budget-section-title">{title}</h2>
        <div className={styles.scroll}>
          <table className={styles.table}>
            <thead>
              <tr>
                <th>Add</th>
                <th>Name</th>
                <th>Amount</th>
                {itemType === 'expense' && <th>Kind</th>}
                <th>Category</th>
                <th>How often</th>
                <th>A date it happens</th>
              </tr>
            </thead>
            <tbody>
              {rows.map(({ bill, index }) => {
                const added = alreadyAdded(bill)
                const note = added ? 'Already in the app' : bill.note
                return (
                  <tr key={index} className={bill.include && !added ? undefined : styles.off}>
                    <td>
                      <input
                        type="checkbox"
                        aria-label={`Add ${bill.name}`}
                        checked={bill.include && !added}
                        disabled={added}
                        onChange={(e) => change(index, { include: e.target.checked })}
                      />
                    </td>
                    <td>
                      <input
                        aria-label="Name"
                        value={bill.name}
                        onChange={(e) => change(index, { name: e.target.value })}
                      />
                      {note && <span className={styles.note}>{note}</span>}
                    </td>
                    <td>
                      <input
                        aria-label={`Amount for ${bill.name}`}
                        className={styles.amount}
                        type="number"
                        min="0"
                        step="0.01"
                        value={Number.isNaN(bill.amount) ? '' : bill.amount}
                        onChange={(e) => change(index, { amount: e.target.valueAsNumber })}
                      />
                    </td>
                    {itemType === 'expense' && (
                      <td>
                        <select
                          aria-label={`Kind for ${bill.name}`}
                          value={bill.expenseMode}
                          onChange={(e) =>
                            change(index, {
                              expenseMode: e.target.value as ParsedBill['expenseMode'],
                            })
                          }
                        >
                          <option value="single">One bill</option>
                          <option value="fund">Spending pot</option>
                        </select>
                      </td>
                    )}
                    <td>
                      <input
                        aria-label={`Category for ${bill.name}`}
                        list={`${itemType}-categories`}
                        value={bill.categoryName}
                        onChange={(e) => change(index, { categoryName: e.target.value })}
                      />
                    </td>
                    <td>
                      <select
                        aria-label={`How often for ${bill.name}`}
                        value={bill.frequency}
                        onChange={(e) =>
                          change(index, { frequency: e.target.value as ImportFrequency })
                        }
                      >
                        {FREQUENCIES.map(([value, label]) => (
                          <option key={value} value={value}>
                            {label}
                          </option>
                        ))}
                      </select>
                    </td>
                    <td>
                      <input
                        aria-label={`Date for ${bill.name}`}
                        type="date"
                        value={bill.firstDate}
                        onChange={(e) => change(index, { firstDate: e.target.value })}
                      />
                    </td>
                  </tr>
                )
              })}
            </tbody>
          </table>
        </div>
      </section>
    )
  }

  return (
    <div className={styles.layout}>
      <section className={`${styles.panel} ${controls.controls}`}>
        <label className={controls.field}>
          <span className={controls.label}>Spreadsheet (.xlsx)</span>
          <input
            className={styles.file}
            type="file"
            accept=".xlsx"
            disabled={busy}
            onChange={(e) => {
              const file = e.target.files?.[0]
              if (file) void upload(file)
            }}
          />
        </label>
        <label className={controls.field}>
          <span className={controls.label}>Account these are paid from</span>
          <select
            className={controls.select}
            value={accountId}
            onChange={(e) => setAccountId(e.target.value)}
          >
            {accounts.map((account) => (
              <option key={account.id} value={account.id}>
                {account.name}
              </option>
            ))}
          </select>
        </label>
        {sheets.length > 1 && (
          <label className={controls.field}>
            <span className={controls.label}>Tab</span>
            <select
              className={controls.select}
              value={sheetIndex}
              onChange={(e) => setSheetIndex(Number(e.target.value))}
            >
              {sheets.map((item, index) => (
                <option key={item.name} value={index}>
                  {item.name}
                </option>
              ))}
            </select>
          </label>
        )}
      </section>

      {sheet && (
        <>
          <datalist id="income-categories">
            {incomeCategories.map((name) => (
              <option key={name} value={name} />
            ))}
          </datalist>
          <datalist id="expense-categories">
            {expenseCategories.map((name) => (
              <option key={name} value={name} />
            ))}
          </datalist>
          {renderGroup('income', 'Income')}
          {renderGroup('expense', 'Bills and spending')}
          <p className={controls.meta}>
            Use a spending pot for things like groceries, where several purchases come out of one
            amount. Everything in its category counts toward it.
          </p>
        </>
      )}

      <div className={styles.footer}>
        {error && (
          <p className={controls.helper} role="alert">
            {error}
          </p>
        )}
        {sheet && (
          <button
            className={controls.button}
            type="button"
            disabled={busy || selected.length === 0}
            onClick={save}
          >
            {busy
              ? 'Saving...'
              : `Add ${selected.length} items (${formatCurrency(
                  selected
                    .filter((bill) => bill.itemType === 'expense')
                    .reduce((sum, bill) => sum + (bill.amount || 0), 0),
                )} of bills)`}
          </button>
        )}
        {busy && !sheet && <p className={controls.meta}>Reading the spreadsheet...</p>}
      </div>
    </div>
  )
}
