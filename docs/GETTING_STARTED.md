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

It starts with categories. A category is a label for grouping money, such as Food or Housing. It has no amount of its own. Bills and spending limits do, and each one goes in a category. The app creates a default set, which you can edit here or later.

It then asks whether to use a spreadsheet or set up by hand.

### Use a spreadsheet

If you budget in a copy of the [Vertex42 weekly budget template](https://www.vertex42.com/ExcelTemplates/weekly-budget.html), upload it as an `.xlsx` file and pick a tab. The app reads the income and expense lists and creates:

- a checking account, if you don't have one yet
- budget periods as long as you choose, such as every two weeks or monthly
- a recurring item for each line with an amount
- the payees you pick from the names in the Payee columns
- the categories you pick from the sheet's own lines, on top of the ones from the first step

The template files transactions under its expense lines. The app keeps categories separate, so a line goes to the category with the same name if there is one, and to **Other** if not. You can change that, or tick lines from the sheet to make them categories too. Each expense is either a **Bill** (one payment when it's due, like rent) or a **Spending limit** (the most to spend across several purchases, like groceries). A line starts as a spending limit if it had more than one transaction in at least half of the tabs that use it. It gets a category of its own, because everything in that category counts toward it.

Budgets don't have to match your paychecks, so give a paycheck its own schedule and payday. Lines are set to **Every budget** unless you change them, which adds them once to each budget. If the column after Difference holds days of the month or dates, you can use them as due dates. Transactions and account balances are not imported.

You check and edit the list before it is saved. Running the import again skips what is already there, even if you moved it to another account since. It stays available later as **Import Spreadsheet** on the dashboard.

### Set up by hand

Work through these sections:

1. Payees
2. Accounts
3. Recurring Items

## 3. Add Accounts

Create the accounts you want to budget against, such as:

- checking
- savings
- credit cards
- loans and lines of credit, such as a HELOC

Make sure each account has a realistic starting balance. For a credit card or loan, enter the amount you owe as a positive number. An account that pays bills also needs a budget schedule of its own.

The spreadsheet import puts every line on one account. To move a bill, open it under **Recurring Items** and change its account. If a line only moves money to another account, such as savings or a payment on a loan, change its type to **Transfer**.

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
