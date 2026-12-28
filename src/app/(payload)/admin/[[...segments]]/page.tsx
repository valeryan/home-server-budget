/* Based on the page Payload generates. If it is ever regenerated, keep `withoutFirstUserPage`. */
import type { Metadata } from 'next'

import config from '@payload-config'
import { RootPage, generatePageMetadata } from '@payloadcms/next/views'
import { getPayload, type SanitizedConfig } from 'payload'
import { importMap } from '@/app/(payload)/admin/importMap'

type Args = {
  params: Promise<{
    segments: string[]
  }>
  searchParams: Promise<{
    [key: string]: string | string[]
  }>
}

export const generateMetadata = ({ params, searchParams }: Args): Promise<Metadata> =>
  generatePageMetadata({ config, params, searchParams })

/**
 * The first user is created with `npm run create-admin`, never on the web. Payload has no
 * option to turn off its "create first user" page: with no users, it redirects every admin
 * page there. Pointing that redirect at the login page means the form is never shown.
 * With users, the config must stay as is, or Payload would redirect the login page away.
 */
async function withoutFirstUserPage(): Promise<SanitizedConfig> {
  const payload = await getPayload({ config })
  const { totalDocs } = await payload.count({ collection: 'users' })
  const original = await config
  if (totalDocs > 0) return original

  const { admin } = original
  return {
    ...original,
    admin: { ...admin, routes: { ...admin.routes, createFirstUser: admin.routes.login } },
  }
}

const Page = ({ params, searchParams }: Args) =>
  RootPage({ config: withoutFirstUserPage(), params, searchParams, importMap })

export default Page
