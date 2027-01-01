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

### Start over

Setup has a button that erases the budget: accounts, transactions, categories, payees, rules, receipts and what was entered
about investments. Logins, email, Google, backups and the bank connections stay. It first makes a backup called
`before-starting-over-...`, which the nightly cleanup never removes. To undo it, go back to that file as above.

### Restore from Google Drive

It takes two things: a file from the "Home budget backups" folder in Google Drive, and the recovery key that was
saved in a password manager. The file also holds `/data/keys` and the kept bank connections, so logins, the bank, email and Google all work again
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

- **Email** sends invites and links to reset a password through any mail server with a password and TLS. It's saved only if a test gets through.
- **A forgotten password** can be reset with a link by email (`Recovery`), once that person has confirmed their address.
  Google's own address counts as confirmed. Without email or an address, anyone else with a login can set a new password
  under Setup, Users, and so can `create-user` on the server. Links use the address the person had the app open at when they saved
  their email, never the one in the request. If the app moves, everyone saves theirs again on their Profile page.
- **Google sign-in** needs an OAuth client of your own, and the page has the steps. People add their Google account to a
  login they already have, or use one to accept an invite, along with a username and a backup password. Any other Google account is turned away.
- **Google Drive** uses the same client, with the `drive.file` permission, which only reaches files the app made. Each
  backup is downloaded and opened again before it counts, and the newest `Backup:Keep` stay.
- `/privacy` and `/terms` open without a login, because Google asks for them. They say what the app does with a Google
  account, so change them when that changes.
- The Google app has to be published ("In production"). While it's in Testing, Google ends the Drive connection
  after 7 days. The permissions used here don't need a review by Google.

## Bank sync

Setup, Bank and accounts connects banks through [Plaid](https://plaid.com) with your own Plaid keys. Keys and connections are kept encrypted and never shown. The key to
them is in `/data/keys` and isn't part of the backups on the server, so keep that folder. Without it no bank can be opened.

- The app checks every `Bank:CheckEvery` and when someone presses "Check now".
- What the bank sent is never edited here. When the bank corrects an amount, what was recorded follows it. Money that nobody has explained still counts, and waits for review.
- Rules run from the top down and the first match wins. Without a rule or a person, nothing gets linked.
- A rule can also look at the date: close to the due date for something recurring, or around the same day each year for anything else.
- When the bank's amount differs from what was entered, the bank's amount is used and the line shows both.
- Something recorded that the bank hasn't sent after 10 days goes to review.
- Anything can count in the budget before or after the one it moved in (`CountsOn`). Its date and the real balance stay as the bank has them. When income comes up to 7 days early and lands in the budget before the one it was due in, Spending asks which one it counts in, or an income can be set to always do that.
- A service that charges by the visit, such as lawn care, has a season, a number of visits and extras with their own price (`Service`).
  Nobody knows the days ahead, so they're estimated: what's left is spread over the rest of the season after the last charge, and a visit
  that hasn't come is never late, it moves along until the season ends. Charges settle visits in order, and an extra is told by its exact price.

### Plaid

- You sign in on Plaid's page, in a new tab. The app picks up the result by itself, even if its own page was closed.
- A free trial connects 10 banks for good. Disconnecting doesn't give one back, and signing in again doesn't take one.
- The way back in to each bank is also in `/data/plaid-connections.key`, encrypted, so an emptied database can use the same
  connections again. Keep that file and `/data/keys` together. Without both, every bank has to be connected as a new one.
- Now and then a bank wants someone to sign in again. That keeps the connection, its accounts and their history.
- A bank that's added from scratch gets new account ids. The page suggests which of your accounts each one is, and picking it
  carries on with its history instead of bringing it in twice.
- "Practice with made-up ones" uses Plaid's Sandbox secret and takes no connections. It's only offered while the budget is
  empty, so before the setup guide, and ending it erases everything but logins, email and Google.

To move the keys and connections to another copy of the app, stop both and let the new one read the old one's data folder:

```sh
podman run --rm -v home-budget_data:/data -v OLD_VOLUME:/from:ro localhost/home-budget take-banks /from
```

They're encrypted again with the new copy's own key, and nothing secret is printed. Then start only the new copy and press
"Use them again" under Setup, Bank and accounts. Never press Disconnect in the old one, because that ends a bank for both.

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
- **It has to fit every household.** `HouseholdTests.cs` has five made-up ones that have little in common. A rule that only
  helps one of them doesn't belong here. What the history can't show is left to the AI or to a choice in the guide.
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
