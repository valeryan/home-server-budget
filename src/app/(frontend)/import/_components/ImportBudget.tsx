'use client'

import { billKey, validateBill, validateBudgetSchedule } from '@/domain/import/billRules'
import { FALLBACK_CATEGORY } from '@/domain/import/parseBudgetSheet'
import type {
  ImportRequest,
  ImportResult,
  ParsedBill,
  ParsedSheet,
  ParsedWorkbook,
  SuggestedPayee,
} from '@/domain/import/types'
import {
  getRecurringScheduleOptions,
  getScheduleOptions,
  scheduleRequiresDetails,
  type DatedScheduleType,
} from '@/domain/schedules'
import { formatCurrency } from '@/shared/formatting'
import Link from 'next/link'
import { useState } from 'react'
import controls from '../../_components/styles.module.scss'
import styles from './styles.module.scss'

interface ImportBudgetProps {
  accounts: { id: string; name: string; hasBudgetSchedule: boolean }[]
  /** Empty when there are no accounts yet */
  defaultAccountId: string
  incomeCategories: string[]
  expenseCategories: string[]
  existingPayees: string[]
  /** itemKeys of every recurring item already in the app */
  existing: string[]
}

const lower = (names: string[]) => names.map((name) => name.trim().toLowerCase())

const sameName = (a: string, b: string) => a.trim().toLowerCase() === b.trim().toLowerCase()

const usesOwnCategory = (bill: ParsedBill) => sameName(bill.categoryName, bill.name)

async function readError(response: Response): Promise<string> {
  const body = await response.json().catch(() => null)
  return body?.error ?? 'Something went wrong. Please try again.'
}

export function ImportBudget({
  accounts,
  defaultAccountId,
  incomeCategories,
  expenseCategories,
  existingPayees,
  existing,
}: ImportBudgetProps) {
  const [accountId, setAccountId] = useState(defaultAccountId)
  const [accountName, setAccountName] = useState('Checking')
  const [balance, setBalance] = useState('')
  const [budgetFrequency, setBudgetFrequency] = useState<DatedScheduleType>('biweekly')
  const [budgetStart, setBudgetStart] = useState('')
  const [useDueDates, setUseDueDates] = useState(true)
  const [sheets, setSheets] = useState<ParsedSheet[]>([])
  const [sheetIndex, setSheetIndex] = useState(0)
  /** Payees not in the app yet, and which of them to add */
  const [payees, setPayees] = useState<(SuggestedPayee & { include: boolean })[]>([])
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [result, setResult] = useState<ImportResult | null>(null)

  const existingKeys = new Set(existing)
  const alreadyAdded = (bill: ParsedBill) => existingKeys.has(billKey(bill))

  const needsBudgets = !accounts.find(({ id }) => id === accountId)?.hasBudgetSchedule
  const budgets = needsBudgets ? { frequency: budgetFrequency, date: budgetStart } : null

  const sheet = sheets[sheetIndex]
  const selected = (sheet?.bills ?? []).filter((bill) => bill.include && !alreadyAdded(bill))
  const dueCount = (sheet?.bills ?? []).filter((bill) => bill.due).length
  const known = {
    income: new Set(lower(incomeCategories)),
    expense: new Set(lower(expenseCategories)),
  }
  /** Lines in use whose name isn't a category in the app, most used first */
  const newCategories = (sheet?.bills ?? [])
    .map((bill, index) => ({ bill, index }))
    .filter(({ bill }) => (bill.used > 0 || bill.include) && !alreadyAdded(bill))
    .filter(
      ({ bill }) => bill.name.trim() && !known[bill.itemType].has(bill.name.trim().toLowerCase()),
    )
    .sort((a, b) => b.bill.used - a.bill.used)
  const addedCategories = newCategories.filter(({ bill }) => usesOwnCategory(bill))

  /** The app's categories, then the ones ticked from the sheet and any others already picked for a line */
  const categoryOptions = (itemType: ParsedBill['itemType']) => {
    const names = [
      ...(itemType === 'income' ? incomeCategories : expenseCategories),
      ...addedCategories
        .filter(({ bill }) => bill.itemType === itemType)
        .map(({ bill }) => bill.name.trim()),
      ...(sheet?.bills ?? [])
        .filter((bill) => bill.itemType === itemType && !alreadyAdded(bill))
        .map((bill) => bill.categoryName.trim()),
    ].filter(Boolean)
    const lowerNames = lower(names)
    return names
      .filter((name, index) => lowerNames.indexOf(name.toLowerCase()) === index)
      .sort((a, b) => a.localeCompare(b))
  }

  const applyDueDates = (use: boolean, all: ParsedSheet[]) => {
    setUseDueDates(use)
    setSheets(
      all.map((item) => ({
        ...item,
        bills: item.bills.map((bill) =>
          bill.due
            ? {
                ...bill,
                ...(use ? bill.due : { frequency: 'every_budget', date: '' }),
              }
            : bill,
        ),
      })),
    )
  }

  const upload = async (file: File) => {
    setBusy(true)
    setError(null)
    setSheets([])
    try {
      const body = new FormData()
      body.set('file', file)
      const response = await fetch('/api/frontend/import/sheet', { method: 'POST', body })
      if (!response.ok) throw new Error(await readError(response))
      const parsed = (await response.json()) as ParsedWorkbook
      const known = new Set(existingPayees.map((name) => name.toLowerCase()))
      applyDueDates(true, parsed.sheets)
      setPayees(
        parsed.payees
          .filter(({ name }) => !known.has(name.toLowerCase()))
          .map((payee) => ({ ...payee, include: payee.count > 1 })),
      )
      setSheetIndex(0)
    } catch (uploadError) {
      setError(uploadError instanceof Error ? uploadError.message : 'The upload failed.')
    } finally {
      setBusy(false)
    }
  }

  const save = async () => {
    const problem =
      (!accountId && !accountName.trim() && 'Name the account.') ||
      (!accountId && balance.trim() === '' && 'Enter the account balance.') ||
      (budgets && validateBudgetSchedule(budgets)) ||
      selected.map(validateBill).find(Boolean)
    if (problem) {
      setError(problem)
      return
    }
    setBusy(true)
    setError(null)
    try {
      const response = await fetch('/api/frontend/import/budget', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          account: accountId ? { id: accountId } : { name: accountName, balance: Number(balance) },
          budgets,
          bills: selected,
          categories: addedCategories.map(({ bill: { itemType, name } }) => ({ itemType, name })),
          payees: payees.filter((payee) => payee.include).map((payee) => payee.name),
        } satisfies ImportRequest),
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
        <p className={controls.meta}>
          Is something paid from another account, or moved to one, like savings or a loan payment?
          Add that account, then open the item to change its account or make it a transfer.
        </p>
        <div className={controls.actions}>
          <Link className="budget-button" href={`/?account=${result.accountId}`}>
            See the budget
          </Link>
          <Link className="budget-button-secondary" href="/admin/collections/recurring-items">
            Edit recurring items
          </Link>
          <Link className="budget-button-secondary" href="/admin/collections/accounts/create">
            Add an account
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
    const options = categoryOptions(itemType)

    return (
      <section className={styles.panel}>
        <h2 className="budget-section-title">{title}</h2>
        {itemType === 'income' && (
          <p className={controls.meta}>
            “Every budget” adds a line once to each budget. If a paycheck comes on its own days,
            pick how often instead, such as Bi-weekly, and enter a payday.
          </p>
        )}
        {itemType === 'expense' && (
          <div className={controls.meta}>
            <p>
              <strong>Bill:</strong> One payment when it’s due, like rent or electric.
            </p>
            <p>
              <strong>Spending limit:</strong> The most to spend across several purchases, like
              groceries or gas. Everything in its category counts toward the limit.
            </p>
          </div>
        )}
        <div className={styles.scroll}>
          <table className={styles.table}>
            <thead>
              <tr>
                <th>Add</th>
                <th>Name</th>
                <th>Amount</th>
                {itemType === 'expense' && <th>Type</th>}
                <th>Category</th>
                <th>How often</th>
                <th>A date it happens</th>
              </tr>
            </thead>
            <tbody>
              {rows.map(({ bill, index }) => {
                const added = alreadyAdded(bill)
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
                        onChange={(e) =>
                          change(index, {
                            name: e.target.value,
                            ...(usesOwnCategory(bill) && { categoryName: e.target.value }),
                          })
                        }
                      />
                      {added && <span className={styles.note}>Already in the app</span>}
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
                          aria-label={`Type for ${bill.name}`}
                          value={bill.expenseMode}
                          onChange={(e) =>
                            change(
                              index,
                              e.target.value === 'fund'
                                ? { expenseMode: 'fund', categoryName: bill.name }
                                : { expenseMode: 'single' },
                            )
                          }
                        >
                          <option value="single">Bill</option>
                          <option value="fund">Spending limit</option>
                        </select>
                      </td>
                    )}
                    <td>
                      <select
                        aria-label={`Category for ${bill.name}`}
                        value={options.find((name) => sameName(name, bill.categoryName)) ?? ''}
                        onChange={(e) => change(index, { categoryName: e.target.value })}
                      >
                        {options.map((name) => (
                          <option key={name} value={name}>
                            {name}
                          </option>
                        ))}
                      </select>
                    </td>
                    <td>
                      <select
                        aria-label={`How often for ${bill.name}`}
                        value={bill.frequency}
                        onChange={(e) =>
                          change(index, { frequency: e.target.value as ParsedBill['frequency'] })
                        }
                      >
                        {getRecurringScheduleOptions().map(({ value, label }) => (
                          <option key={value} value={value}>
                            {label}
                          </option>
                        ))}
                      </select>
                    </td>
                    <td>
                      {scheduleRequiresDetails(bill.frequency) && (
                        <input
                          aria-label={`Date for ${bill.name}`}
                          type="date"
                          value={bill.date}
                          onChange={(e) => change(index, { date: e.target.value })}
                        />
                      )}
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

  const renderCategories = () => {
    if (newCategories.length === 0) return null

    return (
      <section className={styles.panel}>
        <h2 className="budget-section-title">
          Categories from your sheet ({addedCategories.length} to add)
        </h2>
        <p className={controls.meta}>
          A category is a label for grouping money, like Food or Housing. Bills and spending limits
          are the amounts you plan, and each one goes in a category. Every line below can use the
          categories you already have. These lines aren’t categories yet, so tick any you want to
          add to the Category lists too. The number is how many transactions use the line.
        </p>
        <div className={styles.payees}>
          {newCategories.map(({ bill, index }) => (
            <label key={index} className={styles.option}>
              <input
                type="checkbox"
                checked={usesOwnCategory(bill)}
                // A spending limit needs a category to count
                disabled={bill.include && bill.expenseMode === 'fund'}
                onChange={(e) =>
                  change(index, {
                    categoryName: e.target.checked ? bill.name : FALLBACK_CATEGORY[bill.itemType],
                  })
                }
              />
              {bill.name}
              {bill.used > 0 && <span className={controls.meta}>{bill.used}</span>}
            </label>
          ))}
        </div>
      </section>
    )
  }

  const renderPayees = () => {
    if (payees.length === 0) return null
    const boxes = (repeated: boolean) => (
      <div className={styles.payees}>
        {payees.map(({ name, count, include }, index) =>
          count > 1 === repeated ? (
            <label key={name} className={styles.option}>
              <input
                type="checkbox"
                checked={include}
                onChange={(e) =>
                  setPayees(
                    payees.map((payee, i) =>
                      i === index ? { ...payee, include: e.target.checked } : payee,
                    ),
                  )
                }
              />
              {name}
              {repeated && <span className={controls.meta}>{count}</span>}
            </label>
          ) : null,
        )}
      </div>
    )
    const once = payees.filter((payee) => payee.count === 1).length

    return (
      <section className={styles.panel}>
        <h2 className="budget-section-title">
          Payees ({payees.filter((payee) => payee.include).length} to add)
        </h2>
        <p className={controls.meta}>
          Names from the Payee column of every tab, with how often each was used.
        </p>
        {boxes(true)}
        {once > 0 && (
          <details>
            <summary>{once} used only once</summary>
            {boxes(false)}
          </details>
        )}
      </section>
    )
  }

  return (
    <div className={styles.layout}>
      <section className={`${styles.panel} ${controls.controls}`}>
        {accounts.length > 0 && (
          <label className={controls.field}>
            <span className={controls.label}>Account</span>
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
              <option value="">New account</option>
            </select>
          </label>
        )}
        {!accountId && (
          <>
            <label className={controls.field}>
              <span className={controls.label}>Account to budget for</span>
              <input
                className={controls.input}
                value={accountName}
                onChange={(e) => setAccountName(e.target.value)}
              />
            </label>
            <label className={controls.field}>
              <span className={controls.label}>Its balance today</span>
              <input
                className={controls.input}
                type="number"
                step="0.01"
                value={balance}
                onChange={(e) => setBalance(e.target.value)}
              />
            </label>
          </>
        )}
        {needsBudgets && (
          <>
            <label className={controls.field}>
              <span className={controls.label}>Start a new budget</span>
              <select
                className={controls.select}
                value={budgetFrequency}
                onChange={(e) => setBudgetFrequency(e.target.value as DatedScheduleType)}
              >
                {getScheduleOptions().map(({ label, value }) => (
                  <option key={value} value={value}>
                    {label}
                  </option>
                ))}
              </select>
            </label>
            {scheduleRequiresDetails(budgetFrequency) && (
              <label className={controls.field}>
                <span className={controls.label}>A day one starts</span>
                <input
                  className={controls.input}
                  type="date"
                  value={budgetStart}
                  onChange={(e) => setBudgetStart(e.target.value)}
                />
              </label>
            )}
          </>
        )}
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
          {dueCount > 0 && (
            <label className={styles.option}>
              <input
                type="checkbox"
                checked={useDueDates}
                onChange={(e) => applyDueDates(e.target.checked, sheets)}
              />
              The column after Difference has a day or date on {dueCount} lines. Use them as due
              dates
            </label>
          )}
          {renderCategories()}
          {renderGroup('income', 'Income')}
          {renderGroup('expense', 'Bills and spending')}
          {renderPayees()}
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
