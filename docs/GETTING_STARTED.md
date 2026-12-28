# Getting Started

This guide covers the first setup steps after the app is running on your home server.

The normal access pattern is through your reverse proxy at:

`https://${HOST}`

This deployment expects the proxy layer to come from:

- https://github.com/valeryan/home-server

## 1. Open the Admin

Go to:

`https://${HOST}/admin`

Log in. If you have no user yet, create the first one from the server. This can only be
done from the command line:

```bash
docker compose exec payload npm run create-admin
```

## 2. Complete the Setup Wizard

The admin dashboard opens into a setup wizard until setup is marked complete.

Work through these sections:

1. Categories
2. Payees
3. Accounts
4. Recurring Items

The app seeds income and expense categories automatically, so this step is mostly for review and customization.

## 3. Add Accounts

Create the accounts you want to budget against, such as:

- checking
- savings
- credit cards

Make sure each account has a realistic starting balance.

## 4. Add Recurring Items

Recurring items are the planning templates for your budget. Each one is an `income`, `expense`, or `transfer`.

Typical examples:

- paycheck
- rent or mortgage
- utilities
- subscriptions
- savings transfer
- debt payment

Each recurring item can include:

- amount
- schedule
- category
- payee
- source or destination account

### Import from a spreadsheet

If you already budget in a copy of the Vertex42 weekly budget template, open **Import Bills** from the dashboard and upload the `.xlsx` file. Add the account first, because imported items belong to it.

The import reads the income and expense lists: names, budgeted amounts, and due dates from the column after Difference or from names like `HOA, 1,4,7,10`. Each line becomes a recurring item and a category of the same name. Transactions and account balances are not imported.

- If the workbook has `1st` and `2nd` tabs, they are combined with `Template` into one list of usual bills. Otherwise pick a tab.
- Tabs named for a pay date, such as `12-17-2026`, set the paycheck schedule. Their actual totals are only used to point out bills that look wrong.
- Choose another account for any bill the main account doesn't pay.

Check the guesses before saving. Items an account already has are skipped.

## 5. Create Budgets

After setup is complete, use the admin dashboard to create budget periods for an account.

A budget defines:

- name
- account
- start date
- end date
- status

Budget items link recurring items into a specific budget period.

## 6. Record Transactions

Transactions are the actual ledger records. They update account balances and can be matched to recurring items.

You can:

- add transactions manually
- create transactions from budget-related workflows
- sync supported accounts through Teller if that integration is configured

## 7. Optional: Enable Integrations

### Teller

To use Teller account linking and sync:

- set `NEXT_PUBLIC_TELLER_APP_ID`
- optionally set `NEXT_PUBLIC_TELLER_ENV`
- add Teller client certificates in `certs/`

### Ollama

To use AI transaction insights:

- make sure Ollama is reachable
- set `OLLAMA_URL` if you are not using the default
- set `OLLAMA_MODEL` if you want a specific model

## Helpful Commands

```bash
npm install
docker compose up -d
docker compose logs -f
npm run lint
npm test
```
