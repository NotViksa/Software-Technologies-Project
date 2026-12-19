# Software Technologies Project

Web platform for a board game café with a public catalogue and table/game reservations.

The project is a modular monolith built with ASP.NET Core MVC. It has four layers (Presentation, Application, Domain, Infrastructure) and five functional modules.

## Team and module ownership

| Member | Responsibility |
| --- | --- |
| Member 1 (Viktor) | Public site and catalogue, base dashboard, seed data, Docker, CI, health check |
| Member 2 (Veselin) | Availability, allocation, reservations, state machine, concurrency |
| Member 3 (Ivan) | Inventory, game copies, loans, returns, damage |
| Member 4 (Nadezhda) | Identity, roles, access control, café administration, staff confirmation, audit |
| Member 5 (Daniel) | Email outbox, Brevo integration, acceptance/E2E tests, demo |

The base provides shared entities and infrastructure for modules 2-5. Services, DTOs and domain rules for those modules belong to the responsible member.

## Modules

| Module | Capability |
| --- | --- |
| Public site and catalogue | Home page, game catalogue with search and category filters, game details with copy availability |
| Availability and booking | Slot search by date, party size and duration, automatic table allocation, customer reservations and cancellation |
| Inventory | Game copies, loans and returns, damage tracking |
| Identity and administration | Registration and login, roles, café/zone/table administration, staff confirmation and audit trail |
| Email notifications | Transactional outbox for reservation created/confirmed/cancelled emails, delivered by a background worker through Brevo |

## Technology

- .NET 10 LTS, C#
- ASP.NET Core MVC with Razor views
- ASP.NET Core Identity
- Entity Framework Core and SQL Server
- Bootstrap 5
- xUnit
- Brevo Transactional Email API v3 (typed `HttpClient`, no Brevo SDK)
- Docker Compose and GitHub Actions

Photography is from [Pexels](https://www.pexels.com) under the Pexels license; see `src/BoardGameCafe.Web/wwwroot/images/CREDITS.md`.

## Repository structure

```
src/BoardGameCafe.Web/
  Domain/            entities, enums, domain rules
  Application/       contracts, DTOs, shared result/error types
  Infrastructure/    EF Core, Identity, services, seed data, migrations
  Presentation/      controllers and view models
  Views/             Razor views
  wwwroot/           static assets
tests/BoardGameCafe.Tests/
docs/                proposal, requirements and architecture documents
```

## Local development

Requirements: .NET 10 SDK and SQL Server LocalDB or SQL Server Express.

```powershell
dotnet tool restore
dotnet restore
dotnet build BoardGameCafe.sln
dotnet test BoardGameCafe.sln
dotnet run --project src/BoardGameCafe.Web
```

The default connection string uses LocalDB. Change `ConnectionStrings:DefaultConnection` in `appsettings.json` if needed. Integration tests use SQL Server when `TEST_SQLSERVER_CONNECTION_STRING` is set.

The application applies migrations and seeds demo data at startup. Local health check: `http://localhost:5093/health` (see `Properties/launchSettings.json` for the exact port).

## Docker

Docker Desktop with the WSL 2 backend and Linux containers is required on Windows.

```powershell
Copy-Item .env.example .env
docker compose up --build
```

Open `http://localhost:8080`. Health check: `http://localhost:8080/health`.

`SQL_SA_PASSWORD` must be set in `.env`. The file is ignored by git.

Docker uses its own SQL Server container and the `sqlserver-data` volume, not the LocalDB instance used by `dotnet run`. Data created in Docker is therefore not visible in `(localdb)\mssqllocaldb`. To inspect the database used by the Docker app, connect with SQL Server Management Studio to `localhost,1433`, database `BoardGameCafe`, user `sa`, and the password from `SQL_SA_PASSWORD` in `.env`.

## Demo accounts

| Role | Email | Password |
| --- | --- | --- |
| Manager | manager@boardgamecafe.local | Passw0rd! |
| Employee | employee@boardgamecafe.local | Passw0rd! |
| Customer | customer@boardgamecafe.local | Passw0rd! |

## Customer reservation flow

1. Open `Маси и часове` (`/Reservations`) and choose date, start time, duration, party size and an optional game.
2. `Провери` returns free slots, available tables and a recommended table.
3. `Резервирай` opens the summary; anonymous visitors are sent to login and returned to the search.
4. The customer adds optional notes and confirms. The booking service allocates a table and creates a pending reservation.
5. `Моите резервирания` lists the customer's bookings with status and a cancel action while the reservation is still active.
6. Staff confirm, check in and close reservations from the staff panel.

## Demo walkthrough

1. `docker compose up --build`, then open `http://localhost:8080`.
2. Browse the home page, catalogue filters and a game detail page.
3. Search availability without signing in; `Резервирай` prompts for login.
4. Sign in as the customer, create a reservation, open `Моите резервирания` and cancel it.
5. Sign in as the employee and confirm or check in reservations from the staff panel.
6. Sign in as the manager and review the dashboard and administration pages.

## Email notifications

Creating a reservation and confirming or cancelling it add a pending email row in the same database transaction as the reservation change. Only the customer who owns the reservation is notified; there is no backfill for existing reservations and no email for other statuses. A hosted background worker delivers pending rows through the Brevo Transactional Email API v3 and records retries, permanent failures and provider acceptance.

Sending is disabled by default (`Email:Outbox:Enabled=false`): the application runs without a Brevo key and reservations still produce `Pending` rows. To see a planned row locally without a key, create a reservation and query the outbox:

```powershell
sqlcmd -S "(localdb)\mssqllocaldb" -d BoardGameCafe -E -C -Q "SELECT Status, TemplateKey, AttemptCount, NextAttemptAt FROM dbo.EmailOutboxMessages ORDER BY CreatedAt DESC;"
```

To enable real delivery locally, keep the key and the verified sender outside tracked files (User Secrets or environment variables; the local `.env` is used by Docker Compose and is ignored by git). Use a sender verified in Brevo:

```powershell
dotnet user-secrets set "Email:Brevo:ApiKey" "<your-brevo-api-key>" --project src/BoardGameCafe.Web
dotnet user-secrets set "Email:Brevo:SenderEmail" "verified-sender@example.com" --project src/BoardGameCafe.Web
dotnet user-secrets set "Email:Brevo:SenderName" "Your Cafe Name" --project src/BoardGameCafe.Web
dotnet user-secrets set "Email:Outbox:Enabled" "true" --project src/BoardGameCafe.Web
```

For Docker Compose, set `BREVO_API_KEY`, `BREVO_SENDER_EMAIL` and `EMAIL_OUTBOX_ENABLED=true` in the local ignored `.env`. Tests use a fake HTTP handler and never send real email. See [Email outbox and Brevo integration](docs/email-outbox-brevo.md) for the architecture, configuration reference, retry and lease behavior, safe operational queries and rollback notes.

## Database and migrations

```powershell
dotnet tool run dotnet-ef migrations add <Name> --project src/BoardGameCafe.Web --startup-project src/BoardGameCafe.Web --output-dir Infrastructure/Persistence/Migrations
dotnet tool run dotnet-ef database update --project src/BoardGameCafe.Web --startup-project src/BoardGameCafe.Web
```

Only one member should add a migration at a time to avoid merge conflicts.

## Branching and workflow

- `main` is protected and always buildable.
- Work happens on `feature/<short-description>` branches.
- Every change goes through a pull request and at least one review.
- CI runs `build-and-test` on every push and pull request: restore, release build, SQL Server 2022 service and all tests.
- CI runs `docker-smoke` on pull requests and `main`: builds the Compose stack and waits for `/health`.
- A task is complete when it has code, tests, review and short documentation.

## Google and Facebook login

External login is optional and enabled only when credentials are configured. Set `Authentication:Google:ClientId`/`ClientSecret` or `Authentication:Facebook:AppId`/`AppSecret` in configuration or environment variables. Local login remains available.
