import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { askOllamaForInsight, findRecurringCandidates } from '@/integrations/ollama/insight'

vi.mock('@/domain/schedules/utils', async () => {
  const actual = await vi.importActual<typeof import('@/domain/schedules/utils')>(
    '@/domain/schedules/utils',
  )

  return {
    ...actual,
    getOccurrences: vi.fn(() => [new Date('2026-04-09T00:00:00.000Z')]),
  }
})

describe('findRecurringCandidates', () => {
  const payload = {
    find: vi.fn(),
  }

  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('excludes fund-style expense recurring items from AI candidate suggestions', async () => {
    payload.find.mockResolvedValue({
      docs: [
        {
          id: 'rec-fund',
          itemType: 'expense',
          expenseMode: 'fund',
          name: 'Groceries',
          amount: 600,
          scheduleType: 'monthly',
        },
        {
          id: 'rec-single',
          itemType: 'expense',
          expenseMode: 'single',
          name: 'Netflix',
          amount: 19.99,
          scheduleType: 'monthly',
        },
      ],
      totalDocs: 2,
    })

    const candidates = await findRecurringCandidates(
      payload as never,
      'expense',
      19.99,
      '2026-04-09',
      'NETFLIX.COM',
    )

    expect(candidates).toEqual([
      {
        id: 'rec-single',
        name: 'Netflix',
        amount: 19.99,
        nextOccurrence: '2026-04-09',
      },
    ])
  })
})

describe('askOllamaForInsight', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('turns off hidden reasoning and reads the JSON answer', async () => {
    const fetchMock = vi.fn(async (_url: string, _init: RequestInit) =>
      Response.json({
        response: '{"payee":"Kroger","category":"Food","recurringItem":null,"confidence":"high"}',
      }),
    )
    vi.stubGlobal('fetch', fetchMock)

    const result = await askOllamaForInsight('KROGER #0482', 42.5, 'expense', ['Food'], [])

    expect(JSON.parse(fetchMock.mock.calls[0][1].body as string)).toMatchObject({ think: false })
    expect(result).toMatchObject({ payee: 'Kroger', category: 'Food', confidence: 'high' })
  })
})
