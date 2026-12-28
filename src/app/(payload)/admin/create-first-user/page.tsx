/**
 * Replaces Payload's "create first user" form. Signup over the web is blocked (see
 * blockPublicSignup), so this page only explains how to create the first account.
 * Payload sends visitors here whenever there are no users.
 */
import config from '@payload-config'
import { redirect } from 'next/navigation'
import { getPayload } from 'payload'

export const dynamic = 'force-dynamic'

export default async function NoUsersPage() {
  const payload = await getPayload({ config })
  const { totalDocs } = await payload.count({ collection: 'users' })
  if (totalDocs > 0) redirect('/admin/login')

  return (
    <main style={{ margin: '4rem auto', maxWidth: '36rem', padding: '0 1.5rem' }}>
      <h1>No accounts yet</h1>
      <p>Accounts are created on the server. Run this there, then reload:</p>
      <pre>
        <code>docker compose exec payload npm run create-admin</code>
      </pre>
    </main>
  )
}
