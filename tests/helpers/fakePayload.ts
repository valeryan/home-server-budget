import { vi } from 'vitest'

type Doc = Record<string, unknown>
type Where = Record<string, unknown>

/** Dates are compared as text, which works because they are all ISO strings in UTC */
const OPERATORS: Record<string, (value: string, operand: string) => boolean> = {
  equals: (value, operand) => value === operand,
  in: (value, operand) => operand.includes(value),
  less_than: (value, operand) => value < operand,
  less_than_equal: (value, operand) => value <= operand,
  greater_than_equal: (value, operand) => value >= operand,
}

function matches(doc: Doc, where: Where): boolean {
  return Object.entries(where).every(([key, condition]) => {
    if (key === 'and') return (condition as Where[]).every((part) => matches(doc, part))
    if (key === 'or') return (condition as Where[]).some((part) => matches(doc, part))
    const value = key.split('.').reduce<unknown>((at, name) => (at as Doc | undefined)?.[name], doc)
    return Object.entries(condition as Doc).every(([operator, operand]) =>
      OPERATORS[operator](value as string, operand as string),
    )
  })
}

/** Just enough of Payload to hold documents in memory */
export function fakePayload(initial: Record<string, Doc[]> = {}) {
  const db: Record<string, Doc[]> = structuredClone(initial)
  const all = (collection: string) => (db[collection] ??= [])
  let nextId = 1

  return {
    db,
    find: vi.fn(async ({ collection, where = {}, sort = '', limit = 0 }) => {
      const found = all(collection).filter((doc) => matches(doc, where))
      const field = sort.replace('-', '')
      if (field) found.sort((a, b) => String(a[field]).localeCompare(String(b[field])))
      if (sort.startsWith('-')) found.reverse()
      return { docs: limit ? found.slice(0, limit) : found, totalDocs: found.length }
    }),
    findByID: vi.fn(async ({ collection, id }) => {
      const doc = all(collection).find((d) => d.id === id)
      if (!doc) throw new Error('Not Found')
      return doc
    }),
    create: vi.fn(async ({ collection, data }) => {
      const doc = { id: `${collection}-${nextId++}`, ...data }
      all(collection).push(doc)
      return doc
    }),
    update: vi.fn(async ({ collection, id, data }) =>
      Object.assign(all(collection).find((d) => d.id === id)!, data),
    ),
    delete: vi.fn(async ({ collection, id, where = { id: { equals: id } } }) => {
      db[collection] = all(collection).filter((doc) => !matches(doc, where))
    }),
  }
}
