import { beforeEach, describe, expect, it, vi } from 'vitest'
import { matchTransaction, type RawTellerTransaction } from '@/domain/matching/engine'

const { getOrCreateInsightMock } = vi.hoisted(() => ({
  getOrCreateInsightMock: vi.fn(),
}))

vi.mock('@/integrations/ollama/insight', () => ({
  getOrCreateInsight: getOrCreateInsightMock,
}))

describe('matchTransaction', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    getOrCreateInsightMock.mockResolvedValue(null)
  })

  it('preserves the raw bank description instead of replacing it with Teller counterparty metadata', async () => {
    const payload = {
      find: vi.fn().mockResolvedValue({ docs: [], totalDocs: 0 }),
    }

    const raw: RawTellerTransaction = {
      id: 'tx_1',
      account_id: 'acct_1',
      date: '2026-04-14',
      description: 'Point Of Sale Withdrawal SHELL / SERVICE STATION SPRINGFIELD USUS',
      amount: '-16.18',
      type: 'other',
      status: 'posted',
      details: {
        counterparty: {
          name: 'SHELL',
          type: 'organization',
        },
      },
    }

    const result = await matchTransaction(payload as never, raw, true)

    expect(result.description).toBe(raw.description)
    expect(result.displayTitle).toBeNull()
    expect(payload.find).toHaveBeenCalledWith(
      expect.objectContaining({
        collection: 'match-rules',
      }),
    )
  })

  it('applies rule fields when a match rule exists', async () => {
    const payload = {
      find: vi.fn().mockResolvedValue({
        docs: [
          {
            id: 'rule-1',
            name: 'Amazon',
            descriptionPattern: 'AMAZON',
            transactionType: 'expense',
            payee: { id: 'payee-1', name: 'Amazon' },
            expenseCategory: { id: 'cat-1' },
            recurringItem: { id: 'rec-1' },
          },
        ],
        totalDocs: 1,
      }),
    }

    const raw: RawTellerTransaction = {
      id: 'tx_rule',
      account_id: 'acct_1',
      date: '2026-04-14',
      description: 'Point Of Sale Withdrawal AMAZON / MARK* A111X1111 AMAZON.COM/MAWAUS',
      amount: '-30.21',
      type: 'other',
      status: 'posted',
      details: {},
    }

    const result = await matchTransaction(payload as never, raw, false)

    expect(result.matchConfidence).toBe('auto_rule')
    expect(result.payeeId).toBe('payee-1')
    expect(result.displayTitle).toBe('Amazon')
    expect(result.expenseCategoryId).toBe('cat-1')
    expect(result.recurringItemId).toBe('rec-1')
    expect(getOrCreateInsightMock).not.toHaveBeenCalled()
  })

  it('caches AI insight but does not auto-apply AI fields during sync', async () => {
    const payload = {
      find: vi.fn().mockResolvedValue({ docs: [], totalDocs: 0 }),
    }

    getOrCreateInsightMock.mockResolvedValue({
      insightId: 'insight-1',
      status: 'pending',
      expenseCategoryId: 'cat-1',
      incomeCategoryId: null,
      recurringItemId: 'rec-1',
      payeeId: 'payee-1',
      payeeName: 'Amazon',
    })

    const raw: RawTellerTransaction = {
      id: 'tx_ai',
      account_id: 'acct_1',
      date: '2026-04-14',
      description: 'Point Of Sale Withdrawal AMAZON / MKTPL*A000X0000 Amzn.com/billWAUS',
      amount: '-28.62',
      type: 'other',
      status: 'posted',
      details: {},
    }

    const result = await matchTransaction(payload as never, raw, false)

    expect(getOrCreateInsightMock).toHaveBeenCalledWith(
      payload,
      raw,
      raw.description,
      'expense',
      28.62,
      false,
    )
    expect(result.matchConfidence).toBe('unmatched')
    expect(result.payeeId).toBeNull()
    expect(result.displayTitle).toBeNull()
    expect(result.expenseCategoryId).toBeNull()
    expect(result.incomeCategoryId).toBeNull()
    expect(result.recurringItemId).toBeNull()
    expect(result.matchLabel).toBe('AI cached → Amazon')
  })

  it('does not auto-apply accepted insight fields unless a rule matches', async () => {
    const payload = {
      find: vi.fn().mockResolvedValue({ docs: [], totalDocs: 0 }),
    }

    getOrCreateInsightMock.mockResolvedValue({
      insightId: 'insight-accepted',
      status: 'accepted',
      expenseCategoryId: 'cat-1',
      incomeCategoryId: null,
      recurringItemId: 'rec-1',
      payeeId: 'payee-1',
      payeeName: 'Google',
    })

    const raw: RawTellerTransaction = {
      id: 'tx_accepted',
      account_id: 'acct_1',
      date: '2026-04-13',
      description: 'Electronic Withdrawal GOOGLE / 000000000 DEBIT - PURCHASE',
      amount: '-102.00',
      type: 'other',
      status: 'posted',
      details: {},
    }

    const result = await matchTransaction(payload as never, raw, false)

    expect(result.matchConfidence).toBe('unmatched')
    expect(result.payeeId).toBeNull()
    expect(result.displayTitle).toBeNull()
    expect(result.expenseCategoryId).toBeNull()
    expect(result.recurringItemId).toBeNull()
    expect(result.matchLabel).toBe('AI cached → Google')
  })
})
