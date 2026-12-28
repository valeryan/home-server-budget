/// <reference types="vite/client" />
import config from '@payload-config'
import { describe, expect, it, vi } from 'vitest'

const { auth, find } = vi.hoisted(() => ({
  auth: vi.fn().mockResolvedValue({ user: null }),
  find: vi.fn(),
}))

vi.mock('@/payload/client', () => ({ getPayloadClient: async () => ({ auth, find }) }))
vi.mock('payload', async (importOriginal) => ({
  ...(await importOriginal<typeof import('payload')>()),
  getPayload: async () => ({ auth, find }),
}))

const routes = import.meta.glob('../../src/app/**/route.ts')
// Payload's own REST and GraphQL handlers, which enforce collection access themselves
const generated = /\[\.\.\.slug\]|graphql/

describe('anonymous access', () => {
  it('is denied for every operation on every app collection', async () => {
    const { collections } = await config
    const anonymous = { req: { user: null }, data: {} } as never

    for (const collection of collections.filter((c) => !c.slug.startsWith('payload-'))) {
      for (const operation of ['create', 'read', 'update', 'delete'] as const) {
        const allowed = await collection.access[operation]?.(anonymous)
        expect(allowed, `${collection.slug} ${operation}`).toBe(false)
      }
    }
  })

  it('cannot create the first user, but a logged-in user can create users', async () => {
    const { collections } = await config
    const users = collections.find((c) => c.slug === 'users')!

    // Payload runs the first endpoint that matches, so ours must come before the built-in one
    const endpoint = (users.endpoints || []).find((e) => e.path === '/first-register')!
    const response = await endpoint.handler({} as never)
    expect(response.status).toBe(404)

    expect(await users.access.create({ req: { user: { id: '1' } } } as never)).toBe(true)
  })

  it('never exposes the bank access token', async () => {
    const { collections } = await config
    const accounts = collections.find((c) => c.slug === 'accounts')!
    const token = accounts.fields.find((f) => 'name' in f && f.name === 'tellerAccessToken')

    expect(token).toMatchObject({ hidden: true })
  })

  it('gets 401 from every custom API route', async () => {
    const custom = Object.entries(routes).filter(([path]) => !generated.test(path))
    expect(custom.length).toBeGreaterThan(0)

    for (const [path, load] of custom) {
      const handlers = (await (load as () => Promise<unknown>)()) as Record<string, (req: unknown) => Promise<Response>>

      for (const method of ['GET', 'POST', 'PATCH', 'PUT', 'DELETE']) {
        if (!handlers[method]) continue

        const url = 'http://localhost/?account=a&startDate=2026-01-01&endDate=2026-01-31'
        const response = await handlers[method]({
          headers: new Headers(),
          url,
          nextUrl: new URL(url),
          json: async () => ({ accountId: 'a', transactionId: 't', accessToken: 'x' }),
        })

        expect(response.status, `${method} ${path}`).toBe(401)
      }
    }
    expect(find).not.toHaveBeenCalled()
  })
})
