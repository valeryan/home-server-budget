# Future Work

## Exact-Amount Rules for Privacy.com-Style Transactions

### Summary

Add an optional "description + exact amount" rule path so vendor-obscured transactions like
Privacy.com can be matched safely without broad description-only rules.

The rule engine already supports amount-aware matching via `amountMin` / `amountMax`. The later
work should make exact-amount matching a first-class rule-creation path in the review flow and
should stop accepted AI insights from silently generating broad description-only rules.

### Key Changes

- Extend the transaction review drawer so "Create/Update Rule" can optionally create a rule tied
  to the current transaction amount.
- Treat this as a general rule capability, not a Privacy.com-only hack, but optimize the UX for
  cases like `PWP / Privacy.com`.
- Use exact amount matching by setting both `amountMin` and `amountMax` to the current transaction
  amount.
- Keep rule evaluation logic unchanged in principle:
  - `descriptionPattern` must match
  - `transactionType` must match if specified
  - exact-amount rules match only when the transaction amount equals the captured amount
- Update the rule upsert logic in `src/app/api/frontend/transaction-insight/route.ts` so:
  - the request can carry a "use exact amount" flag
  - the saved rule includes `amountMin = tx.amount` and `amountMax = tx.amount` when that flag is
    enabled
  - rule lookup/update uses both description and amount semantics so an exact-amount rule does not
    overwrite a generic description-only rule accidentally
- Update the drawer UI in `src/app/(frontend)/spending/_components/TransactionInsightDrawer/index.tsx`
  so:
  - "Create/Update Rule" exposes an opt-in exact-amount control
  - the default remains manual choice in the UI, not automatic
  - the UI makes it clear that exact-amount matching is useful for services like Privacy.com where
    description text alone is too broad
- Change `src/payload/collections/TellerInsights.ts` accepted-insight behavior:
  - accepting an insight alone must no longer auto-create a description-only rule
  - explicit rule creation becomes the only path that creates or updates rules from the review
    workflow
- Preserve backfill behavior, but scoped correctly:
  - when an exact-amount rule is created, backfill applies only to transactions matching both the
    same raw description and the same amount
  - generic rules continue to backfill by description plus any existing range criteria

### Public / Interface Changes

- Add one new request field to the `PATCH /api/frontend/transaction-insight` flow:
  - boolean flag indicating whether to create/update the rule as an exact-amount rule
- No schema changes are required if exact matching is represented using existing `amountMin` /
  `amountMax`.
- No rule-engine API changes are needed beyond using the existing amount fields more deliberately.

### Test Plan

- Add matcher/rule tests covering:
  - description-only rule still matches as today
  - exact-amount rule matches same description and same amount
  - same description with different amount does not match an exact-amount rule
- Add/create rule-flow tests covering:
  - creating a rule from the drawer without exact amount keeps current generic behavior
  - creating a rule with exact amount stores both `amountMin` and `amountMax`
  - exact-amount backfill only updates transactions with matching description and amount
- Add accepted-insight tests covering:
  - accepting an insight no longer auto-creates a description-only rule
  - explicit Create Rule still creates the rule as intended
- Manual verification scenarios:
  - two Privacy.com transactions with same description but different amounts
  - create an exact-amount rule from one transaction
  - confirm only that amount-specific vendor case is backfilled and auto-matched on future syncs

### Assumptions

- Exact amount should be represented with `amountMin === amountMax === transaction.amount`.
- Exact-amount rule creation is opt-in from the UI, not automatic.
- Accepting an AI insight should not create any rule by itself.
- Backfill for exact-amount rules should only touch transactions that match both the raw
  description and the exact amount.
