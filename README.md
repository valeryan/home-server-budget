# Home Budget

A home budget app: ASP.NET Core and Blazor on .NET 10, SQLite, TypeScript for browser code, and one
Podman container behind the proxy from [valeryan/home-server](https://github.com/valeryan/home-server).

It replaces the older Next.js app, which is still on `main`. So far it has logins, the setup pages,
the Overview, Spending, Forecast and Accounts pages, bank sync, rules, AI suggestions, a setup guide, the
budget calculations and nightly backups.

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

The database and the keys that sign the login cookie live in the `data` volume, mounted at `/data`.

## Backups

Every night at `Backup:Time` the app copies the database to `Backup:Folder`, checks the copy and keeps the
newest `Backup:Keep`. It also makes one before an update changes the database, and Setup has a button for it.
The copies are on the same server, so they don't protect against losing the machine.

To go back to one, pick a file from the list and put its name in place of `FILE`:

```sh
podman exec home-budget ls /data/backups
podman stop home-budget
podman run --rm -v home-budget_data:/data --entrypoint sh localhost/home-budget -c \
  'rm -f /data/budget.db-wal /data/budget.db-shm && cp /data/backups/FILE /data/budget.db'
podman start home-budget
```

## Bank sync

Setup, Bank and accounts connects to [SimpleFIN](https://www.simplefin.org) with a setup token. The app trades the token
for a link, which it keeps only in the database, encrypted, and never shows. The key to it is in `/data/keys` and
isn't part of a backup, so after a restore without that folder the app asks for a new token.

- The app checks every `Bank:CheckEvery` and when someone presses "Check now", up to `Bank:MostRequestsPerDay`.
- What the bank sent is never edited. Money that nobody has explained still counts, and waits for review.
- Rules run from the top down and the first match wins. Without a rule or a person, nothing gets linked.
- When the bank's amount differs from what was entered, the bank's amount is used and the line shows both.
- Something recorded that the bank hasn't sent after 10 days goes to review.

To use another bank service, write another `IBankConnector` in `src/HomeBudget/Bank`.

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
- **The app works without it.** Clear `Ai:Address` to turn it off. To use another AI, write another `ILabeler`.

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

`.claude/skills/impeccable` is the [Impeccable](https://github.com/pbakaus/impeccable) design skill,
version 4.13.21 at commit 4216d6b, copied without its automatic edit hook.

Working plans go in `.scratchpad`, which git ignores, so they stay on the machine they were written on.
