import { beforeEach, describe, expect, it, vi } from 'vitest'
import { applyMatchRules, applyRuleToAllMatching } from '@/domain/matching/applyRules'

describe('apply rules overrides', () => {
  const payload = {
    find: vi.fn(),
    update: vi.fn(),
  }

  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('skips overridden transactions during rule backfill', async () => {
    payload.find
      .mockResolvedValueOnce({
        docs: [
          {
            id: 'tx-1',
            description: 'AMAZON PURCHASE',
            type: 'expense',
            amount: 28.62,
            syncSource: 'teller',
            ruleOverride: true,
          },
          {
            id: 'tx-2',
            description: 'AMAZON PURCHASE',
            type: 'expense',
            amount: 28.62,
            syncSource: 'teller',
            ruleOverride: false,
          },
        ],
        totalDocs: 2,
      })

    const applied = await applyRuleToAllMatching(
      payload as never,
      {
        id: 'rule-1',
        name: 'Amazon',
        descriptionPattern: 'AMAZON',
        transactionType: 'expense',
        expenseCategory: { id: 'cat-1' },
      },
    )

    expect(applied).toBe(1)
    expect(payload.update).toHaveBeenCalledTimes(1)
    expect(payload.update).toHaveBeenCalledWith(
      expect.objectContaining({
        id: 'tx-2',
      }),
    )
  })

  it('skips overridden transactions during dashboard rule application', async () => {
    payload.find
      .mockResolvedValueOnce({
        docs: [
          {
            id: 'rule-1',
            name: 'Amazon',
            descriptionPattern: 'AMAZON',
            transactionType: 'expense',
            expenseCategory: { id: 'cat-1' },
            isActive: true,
          },
        ],
        totalDocs: 1,
      })
      .mockResolvedValueOnce({
        docs: [
          {
            id: 'tx-1',
            description: 'AMAZON PURCHASE',
            type: 'expense',
            amount: 28.62,
            account: 'acct-1',
            syncSource: 'teller',
            ruleOverride: true,
          },
          {
            id: 'tx-2',
            description: 'AMAZON PURCHASE',
            type: 'expense',
            amount: 28.62,
            account: 'acct-1',
            syncSource: 'teller',
            ruleOverride: false,
          },
        ],
        totalDocs: 2,
      })

    const result = await applyMatchRules(
      payload as never,
      'acct-1',
      '2026-04-01T00:00:00.000Z',
      '2026-04-30T23:59:59.999Z',
    )

    expect(result.applied).toBe(1)
    expect(payload.update).toHaveBeenCalledTimes(1)
    expect(payload.update).toHaveBeenCalledWith(
      expect.objectContaining({
        id: 'tx-2',
      }),
    )
  })
})
