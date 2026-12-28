# SAP Business One automations

Three small C# jobs that keep SAP Business One healthy overnight, plus a fake SAP server so you can run everything in two minutes without a license.

| Command | Problem | What it does |
|---|---|---|
| `rates` | Without the day's exchange rate, nobody can open a document in foreign currency. | Checks every company database, repairs missing or zero rates with the official rate from Banco Central (PTAX), and reads them back. |
| `job` | A nightly procedure times out, or ends "ok" with no data. | Checks the result, waits longer after each failure, and tries again. |
| `memos` | Journal entry memos are fixed by hand, one by one. | Compares with a CSV and sends only what changed. |

I solved these problems at work with the DI API. This is a new version, written from scratch on the Service Layer, with no company code or data.

## Run it

You need the .NET 8 SDK.

```bash
dotnet run --project src/B1.FakeServer        # terminal 1: the fake SAP
dotnet run --project src/B1.Automations -- rates --dry-run
dotnet run --project src/B1.Automations -- rates
```

```
USD rate for 2026-12-28
  DEMO_BR: Ok (5.4321)
  DEMO_US: Fixed (5.4321)
  DEMO_MX: Fixed (5.4321)
3 of 3 companies ready
```

Run `rates` again and it stays quiet, because there is nothing left to fix. `--dry-run` works with `rates` and `memos` and never writes.

## Use it with a real SAP

1. In `appsettings.json`, set the Service Layer address and the company databases. Remove `fixedRate` to use the official PTAX rate.
2. Set `B1_USER`, `B1_PASSWORD` and, if you want alerts in a chat, `B1_WEBHOOK` as environment variables.
3. Schedule it with Task Scheduler or cron. The exit code is `1` when something still needs a person.

Try it on a test database first. I tested it against the fake server in this repository, which covers only the endpoints used here.

`job` runs a demo. For a real procedure, give `ProcedureJob` a connection from your HANA or SQL Server driver.

## Decisions

- **Read after write.** A `204` from SAP is not proof. The rate is read back before it counts as fixed.
- **Look before retrying.** A timeout can hide a job that finished, so the watchdog counts rows before running it again.
- **One bad company does not stop the others.** Each one has its own session and its own result.
- **Quiet when fine.** People stop reading alerts that arrive every day.

## Layout

```
src/B1.ServiceLayer   HTTP client: login, expired session, pages, SAP errors
src/B1.Automations    the three jobs and the command line
src/B1.FakeServer     in-memory stand-in for the Service Layer
tests/B1.Tests        xUnit tests, no network
```

Not affiliated with SAP. MIT license.
