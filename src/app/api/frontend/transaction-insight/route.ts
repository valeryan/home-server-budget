/**
 * POST /api/frontend/transaction-insight
 *
 * Fetch or create a TellerInsight for a specific transaction.
 * Called when the user opens the insight drawer on the spending page.
 *
 * Body: { transactionId: string; skipAI?: boolean; forceRefresh?: boolean }
 *
 * - Initial drawer open:   skipAI=true  → show what is stored, never call Ollama
 * - "Analyze with AI":     skipAI=false → call Ollama if no cache exists
 * - "Re-analyze" button:   forceRefresh=true → always call Ollama, overwrite cached suggestions
 *
 * Returns the insight document (pending/accepted/rejected) plus the full
 * transaction record so the drawer can pre-populate its form fields.
 */

import {
  applyRuleToAllMatching,
  buildRuleUpdate,
  findMatchingRule,
} from '@/domain/matching/applyRules'
import type { MatchRule } from '@/domain/matching/applyRules'
import { getOrCreateInsight } from '@/integrations/ollama/insight'
import { getPayloadClient } from '@/payload/client'
import type { NextRequest } from 'next/server'
import { NextResponse } from 'next/server'

async function isSpendingLimit(
  payload: Awaited<ReturnType<typeof getPayloadClient>>,
  recurringItemId?: string | null,
): Promise<boolean> {
  if (!recurringItemId) return false
  const item = await payload.findByID({
    collection: 'recurring-items',
    id: recurringItemId,
    depth: 0,
  })
  return item.itemType === 'expense' && item.expenseMode === 'fund'
}

function getRelationId(value: unknown): string | null {
  if (!value) return null
  if (typeof value === 'string') return value
  if (typeof value === 'object' && 'id' in (value as object)) {
    return (value as { id?: string | null }).id ?? null
  }
  return null
}

function getExpectedRuleState(
  tx: Record<string, unknown>,
  matchedRule: MatchRule | null,
): {
  displayTitle: string | null
  payeeId: string | null
  expenseCategoryId: string | null
  incomeCategoryId: string | null
  recurringItemId: string | null
} | null {
  if (!matchedRule) return null

  // Start from empty details so only values that come from the rule are expected
  const update = buildRuleUpdate(
    { ...tx, expenseDetails: undefined, incomeDetails: undefined },
    matchedRule,
  )
  const expenseDetails =
    update.expenseDetails && typeof update.expenseDetails === 'object'
      ? (update.expenseDetails as Record<string, unknown>)
      : null
  const incomeDetails =
    update.incomeDetails && typeof update.incomeDetails === 'object'
      ? (update.incomeDetails as Record<string, unknown>)
      : null

  return {
    displayTitle: typeof update.displayTitle === 'string' ? (update.displayTitle as string) : null,
    payeeId: getRelationId(update.payee),
    expenseCategoryId: getRelationId(expenseDetails?.category),
    incomeCategoryId: getRelationId(incomeDetails?.category),
    recurringItemId: getRelationId(update.matchedRecurringItem),
  }
}

function isDifferentFromRule(
  tx: Record<string, unknown>,
  expectedRuleState: ReturnType<typeof getExpectedRuleState>,
  next: {
    displayTitle?: string | null
    payeeId?: string | null
    expenseCategoryId?: string | null
    incomeCategoryId?: string | null
    recurringItemId?: string | null
  },
): boolean {
  if (!expectedRuleState) return false

  const currentDisplayTitle =
    next.displayTitle !== undefined
      ? next.displayTitle
      : ((tx.displayTitle as string | null) ?? null)
  const currentPayeeId = next.payeeId !== undefined ? next.payeeId : getRelationId(tx.payee)
  const currentRecurringItemId =
    next.recurringItemId !== undefined
      ? next.recurringItemId
      : getRelationId(tx.matchedRecurringItem)

  const currentExpenseCategoryId =
    next.expenseCategoryId !== undefined
      ? next.expenseCategoryId
      : getRelationId((tx.expenseDetails as { category?: unknown } | undefined)?.category)
  const currentIncomeCategoryId =
    next.incomeCategoryId !== undefined
      ? next.incomeCategoryId
      : getRelationId((tx.incomeDetails as { category?: unknown } | undefined)?.category)

  // Only fields the rule sets can conflict with it; the rest are free to edit
  const differs = (current: string | null, expected: string | null) =>
    expected !== null && current !== expected

  return (
    differs(currentDisplayTitle, expectedRuleState.displayTitle) ||
    differs(currentPayeeId, expectedRuleState.payeeId) ||
    differs(currentExpenseCategoryId, expectedRuleState.expenseCategoryId) ||
    differs(currentIncomeCategoryId, expectedRuleState.incomeCategoryId) ||
    differs(currentRecurringItemId, expectedRuleState.recurringItemId)
  )
}

export async function POST(req: NextRequest) {
  try {
    const payload = await getPayloadClient()
    const { user } = await payload.auth({ headers: req.headers })
    if (!user) {
      return NextResponse.json({ error: 'Unauthorized' }, { status: 401 })
    }

    const body = (await req.json()) as {
      transactionId?: string
      skipAI?: boolean
      forceRefresh?: boolean
    }
    const { transactionId, skipAI = false, forceRefresh = false } = body

    if (!transactionId) {
      return NextResponse.json({ error: 'transactionId is required' }, { status: 400 })
    }

    // Load the transaction with full depth
    const tx = await payload.findByID({
      collection: 'transactions',
      id: transactionId,
      depth: 2,
    })

    if (!tx) {
      return NextResponse.json({ error: 'Transaction not found' }, { status: 404 })
    }

    // Only expense/income can have insights (transfers are internal)
    const type = tx.type as 'income' | 'expense' | 'transfer'
    if (type === 'transfer') {
      return NextResponse.json({ transaction: tx, insight: null })
    }

    const insight = await getOrCreateInsight(
      payload,
      // Provide a minimal RawTellerTransaction shape — date is all we need here
      {
        id: '',
        account_id: '',
        date: (tx.date as string).slice(0, 10),
        description: '',
        amount: String(tx.amount),
        type: 'other',
        status: 'posted',
        details: {},
      },
      tx.description as string, // always use raw description as key
      type,
      tx.amount as number,
      skipAI,
      forceRefresh,
    )

    // Load full insight document if one exists, with populated relationships
    let insightDoc: Record<string, unknown> | null = null
    if (insight) {
      const found = await payload.findByID({
        collection: 'teller-insights',
        id: insight.insightId,
        depth: 2,
      })
      insightDoc = found as unknown as Record<string, unknown>
    }

    // Find which rule (if any) currently applies to this transaction
    const matchedRule = await findMatchingRule(payload, {
      description: tx.description as string,
      type: tx.type as string,
      amount: tx.amount as number,
    })

    return NextResponse.json({
      transaction: tx,
      insight: insightDoc,
      matchedRule: matchedRule ?? null,
    })
  } catch (err) {
    const message = err instanceof Error ? err.message : 'Failed to load insight'
    console.error('[transaction-insight]', message)
    return NextResponse.json({ error: message }, { status: 500 })
  }
}

/**
 * PATCH /api/frontend/transaction-insight
 *
 * Save review decisions for an insight + optionally apply to the transaction.
 *
 * Body:
 *   insightId           — the teller-insights doc id (optional, only needed for AI accept path)
 *   transactionId       — the transaction to update immediately
 *   displayTitle        — human readable name to save on this transaction
 *   payeeId             — Payees collection ID (or null)
 *   payeeName           — if set and payeeId is null, creates a new Payee
 *   expenseCategoryId
 *   incomeCategoryId
 *   recurringItemId
 *   createRule          — if true, upserts a match-rule from current values + backfills all matching transactions
 *   accept              — sets insight status to `accepted` when an insight is being confirmed
 */
export async function PATCH(req: NextRequest) {
  try {
    const payload = await getPayloadClient()
    const { user } = await payload.auth({ headers: req.headers })
    if (!user) {
      return NextResponse.json({ error: 'Unauthorized' }, { status: 401 })
    }

    const body = (await req.json()) as {
      insightId?: string
      transactionId: string
      displayTitle?: string
      payeeId?: string | null
      payeeName?: string | null
      expenseCategoryId?: string | null
      incomeCategoryId?: string | null
      recurringItemId?: string | null
      createRule?: boolean
      accept?: boolean
      resetToRule?: boolean
    }

    const {
      transactionId,
      insightId,
      displayTitle,
      payeeName,
      createRule = false,
      accept = false,
      resetToRule = false,
    } = body
    let { payeeId } = body
    const { expenseCategoryId, incomeCategoryId, recurringItemId } = body

    if (!transactionId) {
      return NextResponse.json({ error: 'transactionId is required' }, { status: 400 })
    }

    const linksToLimit = await isSpendingLimit(payload, recurringItemId)

    const tx = await payload.findByID({ collection: 'transactions', id: transactionId, depth: 1 })
    if (!tx) return NextResponse.json({ error: 'Transaction not found' }, { status: 404 })
    if (linksToLimit && tx.type === 'income') {
      throw new Error('Income cannot be linked to a spending limit.')
    }

    const matchedRule = await findMatchingRule(payload, {
      description: tx.description as string,
      type: tx.type as string,
      amount: tx.amount as number,
    })

    if (resetToRule) {
      const resetData: Record<string, unknown> = {
        ruleOverride: false,
        ruleOverrideAt: null,
      }

      if (matchedRule) {
        Object.assign(
          resetData,
          buildRuleUpdate(tx as unknown as Record<string, unknown>, matchedRule),
        )
      }

      await payload.update({
        collection: 'transactions',
        id: transactionId,
        data: resetData as never,
      })

      return NextResponse.json({ ok: true, reset: true, matchedRule: matchedRule?.id ?? null })
    }

    // Create payee if a name was given but no ID
    if (!payeeId && payeeName) {
      const existing = await payload.find({
        collection: 'payees',
        where: { name: { equals: payeeName } },
        limit: 1,
      })
      if (existing.totalDocs > 0) {
        payeeId = existing.docs[0].id as string
      } else {
        const created = await payload.create({
          collection: 'payees',
          data: { name: payeeName } as never,
        })
        payeeId = created.id as string
      }
    }

    // Update the transaction
    const txUpdate: Record<string, unknown> = {}
    if (displayTitle !== undefined) txUpdate.displayTitle = displayTitle || null
    if (payeeId !== undefined) txUpdate.payee = payeeId || null

    if (tx.type === 'expense') {
      if (expenseCategoryId !== undefined) {
        txUpdate.expenseDetails = {
          ...((tx.expenseDetails as Record<string, unknown>) ?? {}),
          category: expenseCategoryId || null,
          ...(payeeId ? { payee: payeeId } : {}),
        }
      } else if (payeeId) {
        txUpdate.expenseDetails = {
          ...((tx.expenseDetails as Record<string, unknown>) ?? {}),
          payee: payeeId,
        }
      }
    } else if (tx.type === 'income') {
      if (incomeCategoryId !== undefined) {
        txUpdate.incomeDetails = {
          ...((tx.incomeDetails as Record<string, unknown>) ?? {}),
          category: incomeCategoryId || null,
          ...(payeeId ? { payee: payeeId } : {}),
        }
      } else if (payeeId) {
        txUpdate.incomeDetails = {
          ...((tx.incomeDetails as Record<string, unknown>) ?? {}),
          payee: payeeId,
        }
      }
    }

    if (recurringItemId !== undefined) {
      txUpdate.matchedRecurringItem = recurringItemId || null

      // It no longer pays the planned item it was recorded for
      if ((recurringItemId || null) !== getRelationId(tx.matchedRecurringItem)) {
        await payload.delete({
          collection: 'budget-items',
          where: { transaction: { equals: transactionId } },
        })
      }
    }

    const expectedRuleState = getExpectedRuleState(
      tx as unknown as Record<string, unknown>,
      matchedRule,
    )
    const shouldSetOverride =
      tx.syncSource === 'teller' &&
      !createRule &&
      isDifferentFromRule(tx as unknown as Record<string, unknown>, expectedRuleState, {
        displayTitle,
        payeeId,
        expenseCategoryId,
        incomeCategoryId,
        recurringItemId,
      })

    if (tx.syncSource === 'teller') {
      txUpdate.ruleOverride = shouldSetOverride
      txUpdate.ruleOverrideAt = shouldSetOverride ? new Date().toISOString() : null
    }

    if (Object.keys(txUpdate).length > 0) {
      await payload.update({
        collection: 'transactions',
        id: transactionId,
        data: txUpdate as never,
      })
    }

    // Update insight if provided (admin AI path)
    if (insightId) {
      const insightUpdate: Record<string, unknown> = {}
      if (payeeId) insightUpdate.acceptedPayee = payeeId
      if (expenseCategoryId) insightUpdate.acceptedExpenseCategory = expenseCategoryId
      if (incomeCategoryId) insightUpdate.acceptedIncomeCategory = incomeCategoryId
      if (recurringItemId && !linksToLimit) insightUpdate.acceptedRecurringItem = recurringItemId
      if (accept) insightUpdate.status = 'accepted'

      if (Object.keys(insightUpdate).length > 0) {
        await payload.update({
          collection: 'teller-insights',
          id: insightId,
          data: insightUpdate as never,
        })
      }
    }

    // Create or update a match-rule from the current form values, then backfill
    if (createRule) {
      const fullTx = await payload.findByID({
        collection: 'transactions',
        id: transactionId,
        depth: 1,
      })
      if (fullTx) {
        const txDescription = fullTx.description as string
        const txType = fullTx.type as string
        const ruleName =
          payeeName ??
          (payeeId
            ? (await payload.findByID({ collection: 'payees', id: payeeId, depth: 0 }))?.name
            : null) ??
          txDescription

        const ruleData: Record<string, unknown> = {
          name: ruleName,
          descriptionPattern: txDescription,
          transactionType: txType,
          isActive: true,
          priority: 0,
        }
        if (payeeId) ruleData.payee = payeeId
        if (expenseCategoryId) ruleData.expenseCategory = expenseCategoryId
        if (incomeCategoryId) ruleData.incomeCategory = incomeCategoryId
        // Linking to a spending limit is a choice about this transaction only
        if (recurringItemId && !linksToLimit) ruleData.recurringItem = recurringItemId

        const existingRules = await payload.find({
          collection: 'match-rules',
          where: { descriptionPattern: { equals: txDescription } },
          limit: 1,
        })

        let savedRule
        if (existingRules.totalDocs > 0) {
          savedRule = await payload.update({
            collection: 'match-rules',
            id: existingRules.docs[0].id as string,
            data: ruleData as never,
            depth: 1,
          })
        } else {
          savedRule = await payload.create({
            collection: 'match-rules',
            data: ruleData as never,
            depth: 1,
          })
        }

        await payload.update({
          collection: 'transactions',
          id: transactionId,
          data: {
            ...buildRuleUpdate(
              fullTx as unknown as Record<string, unknown>,
              savedRule as MatchRule,
            ),
            ruleOverride: false,
            ruleOverrideAt: null,
          } as never,
        })

        // Backfill all matching transactions with the new rule values
        await applyRuleToAllMatching(payload, savedRule as unknown as MatchRule)
      }
    }

    return NextResponse.json({ ok: true, payeeId })
  } catch (err) {
    const message = err instanceof Error ? err.message : 'Failed to save insight'
    console.error('[transaction-insight PATCH]', message)
    return NextResponse.json({ error: message }, { status: 500 })
  }
}
