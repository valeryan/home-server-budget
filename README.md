# Home Budget

A home budget app: ASP.NET Core and Blazor on .NET 10, SQLite, TypeScript for browser code, and one
Podman container behind the proxy from [valeryan/home-server](https://github.com/valeryan/home-server).

It has logins, a setup guide, the Overview, Spending, Forecast and Accounts pages, bank sync, rules,
receipts read from a photo, AI suggestions, invites, optional Google sign-in, and nightly backups that can go to Google Drive, encrypted. An older Next.js app that it replaced is only in the git history.

## Run it on the server

```sh
cp .env.example .env   # then fill in the address
podman-compose build
podman-compose up -d --force-recreate
podman exec -it home-budget dotnet HomeBudget.dll create-user NAME
```

`--force-recreate` matters after a rebuild. Without it the old container keeps running.

`create-user` adds the first login. After that, logins are managed under Setup. Running it for a name that
exists sets a new password.

## Settings

- `.env` holds container values only: the address, the proxy network and the certificate email.
- `src/HomeBudget/appsettings.json` holds everything the app reads. `Proxy:TrustedNetworks` must match
  the proxy network's subnet, or the app won't know it is being served over HTTPS.
- `TimeZone` decides when a day starts. The container itself runs in UTC.
- `appsettings.Development.json` is not tracked. Copy `appsettings.Development.example.json` to start one.

The database and the keys that sign the login cookie and encrypt saved connections live in the `data` volume, mounted at `/data`.

## Backups

Every night at `Backup:Time` the app copies the database to `Backup:Folder`, checks the copy and keeps the
newest `Backup:Keep`. It also makes one before an update changes the database, and Setup has a button for it.
The copies are on the same server, so they don't protect against losing the machine. Setup, Connections can send an
encrypted copy of each one to Google Drive, once someone has saved its recovery key.

To go back to a copy on the server, pick a file from the list and put its name in place of `FILE`:

```sh
podman exec home-budget ls /data/backups
podman stop home-budget
podman run --rm -v home-budget_data:/data --entrypoint sh localhost/home-budget -c \
  'rm -f /data/budget.db-wal /data/budget.db-shm && cp /data/backups/FILE /data/budget.db'
podman start home-budget
```

### Restore from Google Drive

It takes two things: a file from the "Home budget backups" folder in Google Drive, and the recovery key that was
saved in a password manager. The file also holds `/data/keys`, so logins, the bank, email and Google all work again
without setting them up. On a new server, first follow "Run it on the server" up to `podman-compose build`.

```sh
podman stop home-budget   # if it's there
podman run --rm -it -v home-budget_data:/data -v ./FILE.hbb:/backup.hbb:ro localhost/home-budget restore /backup.hbb
podman-compose up -d
```

It asks for the key, checks the backup before changing anything, and keeps the database it replaces in
`/data/before-restore-...`. The file format is described in `src/HomeBudget/Backups/LockedBackup.cs`.

## Connections

Setup, Connections holds everything that talks to another service. Each part is optional, and what it's saved with is
encrypted in the database and never shown.

- **Email** sends invites through any mail server with a password and TLS. It's saved only if a test gets through.
- **Google sign-in** needs an OAuth client of your own, and the page has the steps. People add their Google account to a
  login they already have, or use one to accept an invite. Any other Google account is turned away.
- **Google Drive** uses the same client, with the `drive.file` permission, which only reaches files the app made. Each
  backup is downloaded and opened again before it counts, and the newest `Backup:Keep` stay.
- `/privacy` and `/terms` open without a login, because Google asks for them. They say what the app does with a Google
  account, so change them when that changes.
- The Google app has to be published ("In production"). While it's in Testing, Google ends the Drive connection
  after 7 days. The permissions used here don't need a review by Google.

## Bank sync

Setup, Bank and accounts connects to [SimpleFIN](https://www.simplefin.org) with a setup token. The app trades the token
for a link, which it keeps only in the database, encrypted, and never shows. The key to it is in `/data/keys` and
isn't part of the backups on the server, so after a restore without that folder the app asks for a new token.

- The app checks every `Bank:CheckEvery` and when someone presses "Check now", up to `Bank:MostRequestsPerDay`.
- What the bank sent is never edited. Money that nobody has explained still counts, and waits for review.
- Rules run from the top down and the first match wins. Without a rule or a person, nothing gets linked.
- When the bank's amount differs from what was entered, the bank's amount is used and the line shows both.
- Something recorded that the bank hasn't sent after 10 days goes to review.

To use another bank service, write another `IBankConnector` in `src/HomeBudget/Bank`.

### Trying Plaid

[Plaid](https://plaid.com) may take over from SimpleFIN, so that banks can be connected from inside the app. Until then,
one command connects a real bank and says what Plaid can read there. It runs beside the live app, with a volume of its own:

```sh
podman build -t localhost/home-budget-plaid .
podman run --rm -it -v home-budget-plaid_data:/data localhost/home-budget-plaid try-plaid find "Bank name"
podman run --rm -it -v home-budget-plaid_data:/data localhost/home-budget-plaid try-plaid bank   # or: investments, check, keys
```

- It asks for the Plaid keys the first time, and keeps them encrypted in that volume.
- Below the dashed line it prints no amounts, names or account numbers, so that part can be shared. The sign-in address above it can't.
- Each bank uses one of a trial's 10 connections for good, and the way back in is only in that volume, in
  `plaid-tryout.key` and `keys`. Never delete the volume. A clean copy of the app that uses it starts with the same connections.
- To try it with made-up banks and a Sandbox secret first, add `-e Plaid__Address=https://sandbox.plaid.com` after `-it`.

## Receipts

Add a photo to any entry, or start a new one from it. The browser makes the photo smaller first, which also removes where
it was taken. The same AI reads it in the background, and nothing is saved from it until someone has checked it.

- **Each item gets its own tax rate** when the receipt's numbers show which one it has. Otherwise the tax is shared by price.
- **An item's category** is what it was last time, or the AI's pick.
- **Misreads show up as a total that's off.** A split can't be saved until it adds up to the amount.
- **Photos are kept in the database,** so every backup has them.

## Investments

A 401k, IRA or HSA is an investment account. It has no budget, because what comes out of a paycheck never reaches checking.

- **The bank sends one amount** for what you and your employer put in. The app splits it by what someone entered as their
  share of pay and the match (`InvestmentPlan`).
- **Loans from a 401k aren't sent at all**, so people type them in. Repayments go back into the account and count as neither
  new money nor growth.
- **The words decide what moved**, not the sign (`InvestmentActivity`). Fidelity sends contributions as money going out.
  Rows with unknown wording are pointed out, because they'd otherwise pass for growth.
- **Forecasts are in today's dollars** (`Growth`). The yearly growth is a person's guess on top of rising prices, and cash
  doesn't grow. An HSA counts as all cash until someone says how much of it is in funds.
- **"Debt or 401k?"** (`SpareMoney`) compares two ways that spend the same each month. Taxes and the yearly legal limits
  aren't in it.

## AI suggestions

Setup, Setup guide builds a first budget from the bank's history. Later, whatever no rule sorts gets a suggestion
in review. Nothing is saved until a person agrees, and what was set up by hand is never changed.

- **Code finds the patterns.** `src/HomeBudget/Suggestions/Patterns.cs` groups what the bank wrote and works out
  schedules, usual amounts and transfers. It gives the same answer every time.
- **AI names them.** It is asked once for each payee, for a name, a category from your list, and whether it's a bill.
- **Spending funds are made of places.** Buying somewhere counts toward the fund it was put in. A store that sells
  everything is never put in one without a person choosing it, and a place in no fund waits for review.
- **It runs on this server.** The `ai` container runs [Ollama](https://ollama.com) with `Ai:Model`, reachable only by
  the app, and the bank's text never leaves the machine. It downloads the model (about 6 GB) the first time.
- **The app works without it.** Clear `Ai:Address` to turn it off. To use another AI, write another `ILabeler` and `IReceiptReader`.

The compose file gives it `/dev/dri`, the built-in graphics chip. On a server without one, remove `devices`.

## How the money math works

`src/HomeBudget/Budgeting` has all of it, with no database or page code, and `tests` covers it.

- **Budgets aren't stored.** `BudgetCalendar` works them out from an account's start date and length.
- **Changes apply from a date forward.** Amounts, schedules and budget dates each keep their history.
- **`BudgetBook` adds it all up.** A budget starts with the known balance, or with what the one before it
  should leave. What was paid replaces what was planned, and overspending a fund counts in full.
- **Balances are kept each time they're updated.** The bank doesn't send old ones, and interest on a loan doesn't
  always show up as a transaction, so the payoff chart on Accounts needs them.
- **Debts are negative** in the database and shown as the amount owed.

## Develop

Needs the .NET 10 SDK, the ASP.NET Core runtime and targeting pack, and Node, which only compiles
`src/HomeBudget/Scripts` to JavaScript.

```sh
cd src/HomeBudget
cp appsettings.Development.example.json appsettings.Development.json
dotnet run
```

The app applies database migrations when it starts. To add one after changing the model:

```sh
dotnet tool restore
dotnet ef migrations add NAME -o Data/Migrations
```

Run the tests with `dotnet test`. On a machine without the ASP.NET Core runtime, use the SDK image:

```sh
podman run --rm -v "$PWD":/w -w /w -e SkipTypeScript=true mcr.microsoft.com/dotnet/sdk:10.0 dotnet test
```

Working plans go in `.scratchpad`, which git ignores, so they stay on the machine they were written on.
