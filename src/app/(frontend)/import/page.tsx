import { ImportBudget } from '@/app/(frontend)/import/_components/ImportBudget'
import { billKey } from '@/domain/import/billRules'
import { getPayloadClient } from '@/payload/client'
import { seed } from '@/payload/seed'
import { headers as getHeaders } from 'next/headers'
import Link from 'next/link'
import { redirect } from 'next/navigation'

export const dynamic = 'force-dynamic'

export default async function ImportPage() {
  const payload = await getPayloadClient()
  const { user } = await payload.auth({ headers: await getHeaders() })
  if (!user) redirect('/admin/login')

  // Everyone starts from the same categories, whether they import or set up by hand
  await seed(payload)

  const all = { depth: 0, pagination: false } as const
  const [accounts, incomeCategories, expenseCategories, recurringItems, payees, budgetSchedules] =
    await Promise.all([
      payload.find({ collection: 'accounts', sort: 'name', ...all }),
      payload.find({ collection: 'income-categories', sort: 'name', ...all }),
      payload.find({ collection: 'expense-categories', sort: 'name', ...all }),
      payload.find({ collection: 'recurring-items', ...all }),
      payload.find({ collection: 'payees', ...all }),
      payload.find({ collection: 'budget-schedules', ...all }),
    ])

  return (
    <div className="budget-shell">
      <p className="budget-kicker">
        <Link href={accounts.totalDocs > 0 ? '/' : '/admin'}>← Back</Link>
      </p>
      <h1 className="budget-section-title">Start from a weekly budget spreadsheet</h1>
      <p className="budget-copy">
        This reads the income and expense lists from a copy of the{' '}
        <a href="https://www.vertex42.com/ExcelTemplates/weekly-budget.html">
          Vertex42 weekly budget template
        </a>
        . Nothing is saved until you have checked it, and you can change everything later.
      </p>
      <ImportBudget
        accounts={accounts.docs.map(({ id, name }) => ({
          id,
          name,
          hasBudgetSchedule: budgetSchedules.docs.some((schedule) => schedule.account === id),
        }))}
        defaultAccountId={(accounts.docs.find((a) => a.isDefault) ?? accounts.docs[0])?.id ?? ''}
        incomeCategories={incomeCategories.docs.map((c) => c.name)}
        expenseCategories={expenseCategories.docs.map((c) => c.name)}
        existingPayees={payees.docs.map((p) => p.name)}
        existing={recurringItems.docs.map((item) => billKey(String(item.account), item))}
      />
    </div>
  )
}
