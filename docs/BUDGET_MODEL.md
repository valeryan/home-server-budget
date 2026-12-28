# Budget Model

This document describes the main collections and how they relate to each other in the current app.

## Core Collections

### Accounts

Financial accounts that hold balances, such as checking, savings, credit cards, and loans.

Important fields include:

- `name`
- `accountType`
- `startingBalance`
- `currentBalance`
- optional Teller connection fields

A balance is what the account is worth, so a credit card, loan, or line of credit has a negative one.
The app asks for and shows these as the amount owed. Spending from the account raises that amount,
and a transfer to it lowers it.

### Income Categories and Expense Categories

Reference collections used to classify recurring items and transactions.

These are seeded automatically on startup if the collections are empty.

### Payees

Named people or businesses tied to income and expense activity.

### Recurring Items

Recurring items are the planning templates used throughout the app.

Each recurring item has an `itemType` of:

- `income`
- `expense`
- `transfer`

Depending on type, a recurring item can reference:

- income or expense category
- payee
- account
- from-account and to-account for transfers
- schedule details, or the `every_budget` schedule, which has none and occurs once in every budget
  period

Expense items are either `single` (shown as "Bill", paid by one transaction) or `fund` (shown as
"Spending limit", an amount reserved for a category, such as groceries). Projected expenses include actual spending in a
fund's category plus whatever is left of the fund. Overspending counts in full.

An expense or a transfer can also be linked to a spending limit to count toward it, whatever its
category. An allowance is used up the same way whether it is spent or moved to savings.

### Budgets

Budgets define a date-bounded planning period for a specific account.

A budget automation creates them. A new budget starts on each day of its schedule, and runs until
the day before the next one. If the schedule changes, current and future budgets with nothing
recorded in them are replaced. Budgets in use keep their dates, and a short one can follow to lead
into the new dates.

A budget plans a recurring item once for every time it falls in the period. Each linked
transaction settles one of those, the one closest to its date, or to the due date it was recorded
for. A payment up to five days outside a budget can settle an item in it.

A planned budget starts from the projected balance of the one before it.

Important fields include:

- `name`
- `account`
- `startDate`
- `endDate`
- `status`

### Budget Items

Budget items connect a recurring item to a specific budget period.

They track whether a planned item has been actualized and can optionally point to the transaction that fulfilled it.

### Transactions

Transactions are the ledger records for actual money movement.

Each transaction has a `type` of:

- `income`
- `expense`
- `transfer`

Transactions drive account balance updates and can store:

- category
- payee
- matched recurring item
- Teller metadata for synced records

### Match Rules

Rules used to auto-apply categorization and recurring-item matches to transactions with similar descriptions.

### Teller Insights

Cached AI-assisted transaction suggestions used when Teller-synced transactions need payee, category, or recurring-item suggestions.

## Relationship Summary

- accounts own balances
- recurring items describe planned activity
- budgets group a planning period for one account
- budget items attach recurring items to a budget
- transactions represent actual activity
- match rules and teller insights help classify transactions

## Setup Flow

The current app flow is:

1. Review seeded categories
2. Add payees
3. Add accounts
4. Add recurring items
5. Create budgets
6. Record or sync transactions

## Notes

- The app uses a unified `recurring-items` collection rather than separate income and expense template collections.
- Categories are seeded automatically.
- Teller sync and Ollama insights are optional integrations layered on top of the core budgeting workflow.
