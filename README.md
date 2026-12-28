# Home Budget

The rebuild of the budget app: ASP.NET Core and Blazor on .NET 10, SQLite, TypeScript for browser
code, and one Podman container behind the proxy from
[valeryan/home-server](https://github.com/valeryan/home-server). It starts from the Blazor demo that
proved the stack, so the pages and the made-up numbers in it are still the demo's.

The current app is on `main`.

## Run it on the server

```sh
cp .env.example .env   # then fill in the address
podman-compose build
podman-compose up -d --force-recreate
podman exec -it home-budget dotnet HomeBudget.dll create-user NAME
```

`--force-recreate` matters after a rebuild. Without it the old container keeps running.

`create-user` is the only way to add a login. Run it again with the same name to change the password.

## Settings

- `.env` holds container values only: the address, the proxy network and the certificate email.
- `src/HomeBudget/appsettings.json` holds everything the app reads. `Proxy:TrustedNetworks` must match
  the proxy network's subnet, or the app won't know it is being served over HTTPS.
- `appsettings.Development.json` is not tracked. Copy `appsettings.Development.example.json` to start one.

The database and the keys that sign the login cookie live in the `data` volume, mounted at `/data`.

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

[docs/BUDGET_MODEL.md](docs/BUDGET_MODEL.md) describes the current app's model, kept for reference.

`.claude/skills/impeccable` is the [Impeccable](https://github.com/pbakaus/impeccable) design skill,
version 4.13.21 at commit 4216d6b, copied without its automatic edit hook.

Working plans go in `.scratchpad`, which git ignores, so they stay on the machine they were written on.
