import { beforeEach, describe, expect, it, vi } from 'vitest'

const { getPayloadClientMock, applyRuleToAllMatchingMock } = vi.hoisted(() => ({
  getPayloadClientMock: vi.fn(),
  applyRuleToAllMatchingMock: vi.fn(),
}))

vi.mock('@/payload/client', () => ({
  getPayloadClient: getPayloadClientMock,
}))

vi.mock('@/domain/matching/applyRules', async () => {
  const actual = await vi.importActual<typeof import('@/domain/matching/applyRules')>(
    '@/domain/matching/applyRules',
  )

  return {
    ...actual,
    applyRuleToAllMatching: applyRuleToAllMatchingMock,
  }
})

describe('transaction insight route overrides', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('marks a synced transaction as overridden when saved values differ from the matching rule', async () => {
    const payload = {
      auth: vi.fn().mockResolvedValue({ user: { id: 'user-1' } }),
      findByID: vi
        .fn()
        .mockResolvedValueOnce({
          id: 'tx-1',
          description: 'AMAZON PURCHASE',
          type: 'expense',
          amount: 28.62,
          syncSource: 'teller',
          displayTitle: 'Amazon',
          payee: { id: 'payee-1' },
          expenseDetails: { category: { id: 'cat-rule' }, payee: { id: 'payee-1' } },
          matchedRecurringItem: null,
        }),
      find: vi
        .fn()
        .mockResolvedValueOnce({
          docs: [
            {
              id: 'rule-1',
              name: 'Amazon',
              descriptionPattern: 'AMAZON',
              transactionType: 'expense',
              payee: { id: 'payee-1', name: 'Amazon' },
              expenseCategory: { id: 'cat-rule' },
              isActive: true,
            },
          ],
          totalDocs: 1,
        }),
      update: vi.fn().mockResolvedValue({}),
      create: vi.fn(),
    }

    getPayloadClientMock.mockResolvedValue(payload)

    const { PATCH } = await import('@/app/api/frontend/transaction-insight/route')
    const response = await PATCH({
      headers: new Headers(),
      json: async () => ({
        transactionId: 'tx-1',
        displayTitle: 'Amazon',
        payeeId: 'payee-1',
        expenseCategoryId: 'cat-manual',
        recurringItemId: null,
      }),
    } as never)

    expect(response.status).toBe(200)
    expect(payload.update).toHaveBeenCalledWith(
      expect.objectContaining({
        collection: 'transactions',
        id: 'tx-1',
        data: expect.objectContaining({
          ruleOverride: true,
          ruleOverrideAt: expect.any(String),
        }),
      }),
    )
  })

  it('resets an overridden transaction back to the current rule', async () => {
    const payload = {
      auth: vi.fn().mockResolvedValue({ user: { id: 'user-1' } }),
      findByID: vi.fn().mockResolvedValue({
        id: 'tx-1',
        description: 'AMAZON PURCHASE',
        type: 'expense',
        amount: 28.62,
        syncSource: 'teller',
        displayTitle: 'Custom Amazon',
        payee: { id: 'payee-1' },
        expenseDetails: { category: { id: 'cat-manual' }, payee: { id: 'payee-1' } },
        matchedRecurringItem: null,
        ruleOverride: true,
      }),
      find: vi.fn().mockResolvedValue({
        docs: [
          {
            id: 'rule-1',
            name: 'Amazon',
            descriptionPattern: 'AMAZON',
            transactionType: 'expense',
            payee: { id: 'payee-1', name: 'Amazon' },
            expenseCategory: { id: 'cat-rule' },
            isActive: true,
          },
        ],
        totalDocs: 1,
      }),
      update: vi.fn().mockResolvedValue({}),
      create: vi.fn(),
    }

    getPayloadClientMock.mockResolvedValue(payload)

    const { PATCH } = await import('@/app/api/frontend/transaction-insight/route')
    const response = await PATCH({
      headers: new Headers(),
      json: async () => ({
        transactionId: 'tx-1',
        resetToRule: true,
      }),
    } as never)

    expect(response.status).toBe(200)
    expect(payload.update).toHaveBeenCalledWith(
      expect.objectContaining({
        collection: 'transactions',
        id: 'tx-1',
        data: expect.objectContaining({
          displayTitle: 'Amazon',
          expenseDetails: expect.objectContaining({ category: 'cat-rule', payee: 'payee-1' }),
          ruleOverride: false,
          ruleOverrideAt: null,
        }),
      }),
    )
  })

  // The rule sets only a category; the transaction already has other values
  async function saveWithCategoryOnlyRule(expenseCategoryId: string) {
    const payload = {
      auth: vi.fn().mockResolvedValue({ user: { id: 'user-1' } }),
      findByID: vi.fn().mockResolvedValue({
        id: 'tx-1',
        description: 'SHELL STATION',
        type: 'expense',
        amount: 30,
        syncSource: 'teller',
        expenseDetails: { category: { id: 'cat-rule' } },
      }),
      find: vi.fn().mockResolvedValue({
        docs: [
          {
            id: 'rule-1',
            name: 'Shell',
            descriptionPattern: 'SHELL',
            transactionType: 'expense',
            expenseCategory: { id: 'cat-rule' },
          },
        ],
        totalDocs: 1,
      }),
      update: vi.fn().mockResolvedValue({}),
      create: vi.fn(),
    }
    getPayloadClientMock.mockResolvedValue(payload)

    const { PATCH } = await import('@/app/api/frontend/transaction-insight/route')
    await PATCH({
      headers: new Headers(),
      json: async () => ({
        transactionId: 'tx-1',
        displayTitle: 'SHELL STATION',
        payeeId: null,
        recurringItemId: null,
        expenseCategoryId,
      }),
    } as never)

    return payload.update.mock.calls[0][0].data.ruleOverride
  }

  it('does not flag an override for fields the rule does not set', async () => {
    expect(await saveWithCategoryOnlyRule('cat-rule')).toBe(false)
  })

  it('flags an override when a field the rule sets is changed', async () => {
    expect(await saveWithCategoryOnlyRule('cat-other')).toBe(true)
  })
})
