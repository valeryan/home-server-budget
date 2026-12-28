import { ImportBills } from '@/app/(frontend)/import/_components/ImportBills'
import { billKey } from '@/domain/import/billRules'
import { getPayloadClient } from '@/payload/client'
import { headers as getHeaders } from 'next/headers'
import Link from 'next/link'
import { redirect } from 'next/navigation'

export const dynamic = 'force-dynamic'

export default async function ImportPage() {
  const payload = await getPayloadClient()
  const { user } = await payload.auth({ headers: await getHeaders() })
  if (!user) redirect('/admin/login')

  const all = { depth: 0, pagination: false } as const
  const [accounts, incomeCategories, expenseCategories, recurringItems] = await Promise.all([
    payload.find({ collection: 'accounts', sort: 'name', ...all }),
    payload.find({ collection: 'income-categories', sort: 'name', ...all }),
    payload.find({ collection: 'expense-categories', sort: 'name', ...all }),
    payload.find({ collection: 'recurring-items', ...all }),
  ])

  return (
    <div className="budget-shell">
      <p className="budget-kicker">
        <Link href="/">← Overview</Link>
      </p>
      <h1 className="budget-section-title">Import bills from a spreadsheet</h1>
      <p className="budget-copy">
        Upload the budget spreadsheet to add its paychecks and bills as recurring items. You can
        check and change everything before it is saved.
      </p>
      {accounts.docs.length === 0 ? (
        <p className="budget-copy">
          Bills belong to an account. <Link href="/admin">Add an account first</Link>, then come
          back.
        </p>
      ) : (
        <ImportBills
          accounts={accounts.docs.map(({ id, name }) => ({ id, name }))}
          defaultAccountId={(accounts.docs.find((a) => a.isDefault) ?? accounts.docs[0]).id}
          incomeCategories={incomeCategories.docs.map((c) => c.name)}
          expenseCategories={expenseCategories.docs.map((c) => c.name)}
          existing={recurringItems.docs.map((item) => billKey(String(item.account), item))}
        />
      )}
    </div>
  )
}
