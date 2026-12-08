# BitSprint

BitSprint is a web-based productivity and project management application for organizing projects, assignments, tasks, milestones, and deadlines in a private workspace.

**Live application:** [bitsprint.onrender.com](https://bitsprint.onrender.com/)

## Features

- **Account management:** register with a username and password, sign in, and manage account settings. Successful registration signs the user in and opens the dashboard.
- **Dashboard:** view work item totals, task completion progress, milestone completion, and upcoming or overdue task deadlines.
- **Work items:** create, view, edit, and delete projects and assignments; filter by work item type.
- **Project tasks and milestones:** track individual activities, completion status, and project targets.
- **Deadline management:** choose a date, including today, and optionally specify a time. Deadlines use Philippine time (Asia/Manila).
- **Private, persistent workspace:** account-scoped records are stored in PostgreSQL and retained across sessions.
- **Responsive interface:** use the application on desktop, tablet, and mobile browsers.

## Technology stack

| Layer | Technology |
| --- | --- |
| Language and runtime | C#, .NET 11 |
| Web framework | ASP.NET Core Blazor, Interactive Server |
| User interface | Razor components, MudBlazor, CSS |
| Authentication | ASP.NET Core Identity |
| Data access | Entity Framework Core, Npgsql |
| Database | PostgreSQL hosted on Supabase |
| Testing | xUnit integration tests, Playwright browser checks |
| Deployment | Docker, Render |
| Version control | Git, GitHub |

## Using the application

1. Open the [live application](https://bitsprint.onrender.com/).
2. Register a new account or sign in with an existing username and password.
3. View your dashboard and open **Work Items**.
4. Create a project or assignment. Open a project to manage its tasks and milestones.
5. Set deadlines and update completion status as work progresses.

The public release uses username/password authentication. Email delivery, two-factor authentication and passkey controls are not part of the public release interface.

## Project structure

```text
BitSprint/
├── Components/             # Razor pages, layouts and account UI
├── Data/                   # Database contexts, migrations and Identity key storage
├── Models/                 # Application domain models
├── Services/               # Workspace operations and business logic
├── Tests/
│   └── BitSprint.IntegrationTests/
├── wwwroot/                # Styles and static web assets
├── BitSprint.csproj
├── BitSprint.slnx
├── Dockerfile
└── Program.cs               # Application configuration and service registration
```

## Development setup

Prerequisites: Git, a .NET 11 SDK compatible with the project, and a separately provisioned PostgreSQL development database with TLS certificate verification enabled. Use a development database, not the live production database.

```bash
git clone https://github.com/martianK3jC/BitSprint.git
cd BitSprint
dotnet restore
dotnet build
```

Configure `ConnectionStrings:BitSprintPostgres` through .NET user secrets or the `ConnectionStrings__BitSprintPostgres` environment variable. Use your own database host, credentials and trusted CA configuration, with `SSL Mode=VerifyFull`. Do not commit secrets to the repository.

Apply the PostgreSQL migrations using a designated migration role on the development database. The runtime role is intentionally separate from the migration owner. The development email workflow also requires local Mailpit configuration (`Mailpit:BaseUrl`); it is not the public username/password production configuration.

After configuring the development environment:

```bash
ASPNETCORE_ENVIRONMENT=Development dotnet run --project BitSprint.csproj
```

Open the local URL printed in the terminal. These are development setup requirements, not a complete automated provisioning procedure.

## Testing

The repository includes automated integration tests for account flows, workspace operations, deadline behavior and browser interactions. PostgreSQL-backed tests require an explicitly approved, isolated test database; browser tests require the appropriate Playwright installation. Never enable test writes against the production database.

To build and run the focused duplicate-registration regression tests:

```bash
dotnet build
dotnet test --no-build --filter "FullyQualifiedName~DuplicateUsernameRegistrationShowsErrorWithoutEmailInstructions"
```

## Deployment and security

The public application is deployed on Render using the Dockerfile and a Supabase PostgreSQL database. The default release branch is `main`.

Production configuration is supplied through environment variables and includes database credentials, HTTPS configuration, public account settings, and certificate-protected ASP.NET Core data-protection key storage. Database schema migrations are applied separately from application startup. Production email transport is disabled for this release.

The `/healthz` endpoint provides an application health response; successful sign-in and workspace access are separate checks of database-backed functionality.

## Project status

The current submission release focuses on core productivity functionality, persistent data, responsive layouts, and straightforward navigation. Further UI refinement and expanded verification are future improvements.
