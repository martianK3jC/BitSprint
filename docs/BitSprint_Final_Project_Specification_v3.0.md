# BitSprint — Final Project Specification (v3.0)

**Status:** Finalized implementation baseline (subject to any later professor rubric)\
**Updated:** December 3, 2026\
**Course:** CSIT321 — Application Development
**Specification owner:** Solo student developer (client consultation optional per classroom guidance)\
**Developer:** Solo\
**Course submission:** December 11, 2026\
**Long-term intent:** Public, usable, portfolio-quality web app; not merely a classroom prototype\
**Repository:** Already created and cloned by developer; inspect before making changes

## 1. Executive decision record

This v3.0 is the **developer-approved source of truth** and supersedes v1.0 and v2.0. The old single-user/SQLite/pure CSS/.NET 10/Rider assumptions are revoked. It is a specification, **not proof that the features have been implemented**. Any future changes should be tracked in a change log.

| Area | Approved direction |
|---|---|
| Product | Student-first task and milestone tracker; supports personal projects |
| Framework | .NET 11, ASP.NET Core 11, C# |
| UI | Blazor Web App with **Interactive Server** for application pages |
| Component library | **MudBlazor**, with MudTheme and targeted custom CSS for product branding/responsiveness |
| Authentication | **ASP.NET Core Identity** (Individual Accounts, cookie-based sessions) |
| ORM | Entity Framework Core 11 |
| PostgreSQL EF provider | Npgsql.EntityFrameworkCore.PostgreSQL 11 |
| Database hosting | **Supabase PostgreSQL**, accessed **server-side** through EF Core/Npgsql |
| IDE | **Visual Studio Code** |
| Version control | Existing GitHub repository, frequent incremental commits |
| Hosting | **Render Free Web Service** (proposed; containerized .NET 11, WebSockets), with **Supabase Free** database; check current quotas at deployment |
| Architecture | **Layered modular monolith**, one ASP.NET Core deployable with separated UI, services/domain, and persistence |
| Cost constraint | **₱0 recurring cost**; no required premium service, trial credits, paid add-ons, or custom domain |

**Authentication clarification:** This design uses **ASP.NET Core Identity**, not Supabase Auth. Supabase is the PostgreSQL host. Do not casually combine both authentication schemes; that would add avoidable complexity. Identity credentials and app data are persisted in PostgreSQL, using Identity's established password-hashing and session machinery. The app must not store plaintext passwords.

**Scope clarification:** The **course MVP** must be functional and secure for controlled testing by December 11. Opening unrestricted public registration is a *separate production launch gate* requiring security, email-delivery, hosting and recovery checks. The GitHub source can be public after a secret audit, but a public source repository is not itself a secure deployed service.

## 2. Product definition

**One-sentence pitch:** BitSprint helps students turn assignments and projects into manageable tasks, prioritize work, track milestones, and see what needs attention next.

### Users and jobs to be done

- **Primary:** Students managing coursework, individual academic projects, and deadlines.
- **Secondary:** Individuals managing personal projects using the same workflow.
- **Core jobs:** Capture work; break it into tasks; mark status and priority; see due/overdue work; track milestones and completion; resume on another device.

### Value proposition

A focused experience—simpler than full team collaboration suites—combining a dashboard, Kanban-style workflow, priorities, due-date urgency, and milestones in one place.

### Product principles

1. **User-owned data:** A signed-in user sees only their own workspace.
2. **Save automatically:** Successful edits persist in Supabase PostgreSQL and reappear after sign-in elsewhere.
3. **Clarity over feature count:** Strong empty states, clear urgency, responsive layouts, fast navigation.
4. **Mobile usable:** Forms, dialogs, task views, and navigation work on narrow screens.
5. **Accessible fallback:** Drag-and-drop, if added later, must not be the only way to change task status.
6. **Secure by default:** Authorization is enforced in services/data queries, not only by hiding UI elements.

## 3. Version scopes

### A. Required course MVP — target December 11, 2026

- Registration, login, logout (controlled demonstration accounts are acceptable until email delivery is configured).
- Authenticated dashboard and pages; user-specific data.
- Project/Assignment create, read, update, delete (CRUD).
- Task CRUD within a work item.
- Task status (To Do / In Progress / Done) with a three-column board and accessible status controls.
- Task priority (Low / Medium / High) and due-date urgency (distinct concepts).
- Milestone CRUD, target date and complete/incomplete toggle.
- Task-completion progress and separate milestone counts.
- Task filtering (status and priority) and sorting (due date); basic search is optional if schedule slips.
- PostgreSQL persistence; error handling and input validation.
- Server-side authorization for every read/write/delete operation, including nested tasks/milestones.
- Responsive MudBlazor UI; useful empty/loading/error states.
- Tests for data isolation, basic CRUD, and urgency calculations.
- README, setup directions, verified demo workflow and source repository.

### B. Public-launch gate — required *before* opening the deployed app to arbitrary users

- HTTPS, secure cookie settings, secret handling, database access hardening and backup/recovery review.
- Real email delivery for email confirmation and password reset; correctly configured sender/domain.
- Verify account registration, email-confirmation, sign-in, logout, recovery, and session expiry.
- Production-ready protections against abuse: reasonable rate limits, CSRF/antiforgery protections, user input validation, security logging without secrets.
- Explicit two-account isolation tests, endpoint/component authorization review, and production configuration audit.
- Stable server hosting with WebSocket/SignalR support and persistent data-protection keys across restarts/replicas.
- Privacy notice and a clear way to request account/data deletion; avoid collecting unnecessary personal data.
- A checked deployment pipeline, runtime health monitoring and a recoverable database.

If any production gate fails, keep the application in **private/controlled-demo mode** while retaining a public GitHub repository and showing screenshots or a demo video.

### C. Approved stretch features — implement only after MVP passes acceptance tests

The developer explicitly wants **all five** of the following if schedule permits. Their placement here **does not convert them into December 11 MVP requirements**.

| Order | Feature | Definition of an acceptable first iteration | Dependencies |
|---|---|---|---|
| S1 | **Light and dark mode** | MudBlazor theme toggle with readable colors; preserve preference across logins/devices if user-setting persistence is available | MudBlazor layout, Identity |
| S2 | **Drag-and-drop Kanban** | Drag a task across columns; update status only on a successful server save; restore card on failure; keep button/dropdown fallback | Working status-change service, board |
| S3 | **Calendar view** | Month view of task due dates and milestone target dates; clicking an item opens its details; filter to current user's data | Task/milestone queries, date handling |
| S4 | **Recurring tasks** | Daily/weekly/monthly recurrence rules, clearly generated occurrences, no duplicate creation on repeated requests | Task CRUD, recurrence model, idempotency |
| S5 | **Reminders and notifications** | Start with **in-app** due/overdue notifications; email/push only if a reliable **free** scheduler and sender are available | Urgency service, notification state; reliable scheduling for proactive delivery |

Additional post-MVP ideas: task search, saved filters, profile/timezone preferences, sample demo workspace, and account-deletion UI. Team collaboration, sharing, advanced analytics, AI suggestions, file uploads, and external calendar integrations remain **out of scope** unless explicitly approved as a later release.

**Recommended order is S1 → S2 → S3 → S4 → S5.** If time remains only for one extra, implement S1 completely, then consider S2. Do not jeopardize authentication, isolation, database persistence, or core CRUD to ship a stretch feature.

## 4. Domain terminology

- **ApplicationUser** — ASP.NET Core Identity user, identified by Identity's user ID (string unless configured otherwise).
- **WorkItem** — a top-level container with `Type = Project | Assignment`; its tasks/milestones behave consistently.
- **TaskItem** — an actionable piece of work belonging to one WorkItem.
- **Milestone** — a significant target/checkpoint belonging to one WorkItem, with a required target date.
- **Priority** — user-selected importance (`Low`, `Medium`, `High`).
- **Urgency** — computed from due date (`Overdue`, `Due Today`, `Due Soon`, `Upcoming`, `No Due Date`) and not persisted as a separate editable status.
- **Workflow status** — task state (`ToDo`, `InProgress`, `Done`).

## 5. Functional requirements

| ID | Required behavior | Acceptance intent |
|---|---|---|
| AUTH-01 | Register through ASP.NET Core Identity with email, a permanent username, password, and password confirmation | The form warns before submission that the username is permanent. Email and username are independently unique with case-insensitive matching. Identity stores the password securely. |
| AUTH-02 | Sign in with email and password or an existing passkey, and sign out through Identity cookies | Password sign-in accepts only email. Passkeys include discoverable credentials. Authenticated users reach `/app` and anonymous users are denied protected data. |
| AUTH-03 | Ownership isolation | User A cannot view/modify User B's records via guessed IDs or altered links |
| WORK-01 | CRUD WorkItem (Project or Assignment) | Valid forms, ownership, reliable database persistence |
| TASK-01 | CRUD TaskItem within owned WorkItem | Input validation and parent-ownership validation |
| TASK-02 | Change status across three columns | Board and aggregate counts update correctly |
| TASK-03 | Select independent Low/Medium/High priority | Priority never changes automatically with deadline |
| TASK-04 | Show computed urgency | Due labels follow date rules, completed tasks not overdue |
| TASK-05 | Filter tasks by status/priority and sort by due date | Results deterministic, undated tasks last |
| MILE-01 | CRUD milestone with target date | Owned WorkItem required; can toggle completion |
| PROG-01 | Compute task completion % and milestone completion | Correct at zero tasks and after CRUD/status changes |
| DASH-01 | User-specific dashboard summaries and deadline lists | Does not include other users' data |
| QUAL-01 | Loading, empty, success/error and confirmation states | Recoverable feedback, no silent failed writes |
| QUAL-02 | Responsive MudBlazor interface | Essential flows usable on desktop and mobile |

## 6. Detailed business rules

1. Every WorkItem has a mandatory `OwnerId` referring to the authenticated Identity user. Owner is assigned **server-side** from the current authenticated identity, never trusted from form input.
2. Each TaskItem and Milestone belongs to exactly one WorkItem. Before accessing or changing either child, verify ownership of its parent, ideally in the database query itself.
3. Cross-user resource requests return `404 Not Found` (or a consistent access-denied policy) without leaking private records; never return another user's task title or count.
4. WorkItem Type is `Project` or `Assignment`, with common task/milestone features. A task's default status is `ToDo`; default priority is `Medium`.
5. Priority is manually set. It does not become High automatically because a deadline is near.
6. Urgency uses the **Asia/Manila calendar date** for v3.0. Store a due/target date as a date-only value (`DateOnly`/PostgreSQL `date`), not a UTC timestamp; store audit instants in UTC.
7. A **Done** task displays `Completed`, not `Overdue`, even if its due date was in the past. Otherwise: past date = `Overdue`; today = `Due Today`; tomorrow through 3 calendar days ahead = `Due Soon`; later = `Upcoming`; no date = `No Due Date`.
8. An overdue task retains its existing ToDo/InProgress status. Switching back from Done clears its completion timestamp.
9. Task progress = `Done task count / all task count × 100`; show 0% if no tasks (and an empty-state hint). Display rounded whole percentage. Milestones are not part of the task percentage.
10. WorkItem derived status: `Not Started` when no tasks or all tasks are ToDo; `Completed` when tasks exist and all are Done; `In Progress` otherwise.
11. Milestone completion is separate; incomplete milestones with target dates in the past may show overdue.
12. Deleting an owned WorkItem cascades to its TaskItems and Milestones after confirmation. Deleting another user's WorkItem must fail without affecting anything.
13. Nonblank titles required. Suggested maximums: WorkItem 100 characters, TaskItem 120, Milestone 100, description 1000. Restrict priority/status/type to defined values and validate both UI and server-side.
14. All list, detail, aggregate, and search queries must be scoped by authenticated user; never fetch an unrestricted global dataset and only filter in the UI.
15. Persist user changes in the database before indicating success; show a recoverable error when a save fails.

## 7. Suggested data model

### Identity

Use ASP.NET Core Identity's stock account model and tables, adapting its EF Core provider to PostgreSQL. Consider an `ApplicationUser : IdentityUser` only if a custom field is actually needed.

`UserName` stores the permanent display alias and `Email` supports password sign-in, verification, and recovery. A username has 3–24 ASCII characters, starts with a letter, and uses only letters, digits, or underscores. Preserve display casing and enforce independent uniqueness on Identity-normalized username and email. A verified email change preserves the username and permanent Identity ID. Resource ownership uses that ID. External authentication providers remain disabled for the MVP.

In the single-instance MVP, account-confirmation sends share one server-side, in-memory 60-second window per normalized email. Failed delivery consumes an attempt. Public resend and recovery provide account-neutral feedback. The resend button shows a fixed browser countdown after a valid submission, while the server enforces the send limit. Confirmation links are delivered by email. Signup recovers a saved unconfirmed account after failed delivery and checks persisted state before retrying an uncertain save.

### WorkItem

- `Id`: `Guid` primary key
- `OwnerId`: string, **required** FK to `ApplicationUser.Id`
- `Title`: required, max 100
- `Type`: enum `Project`/`Assignment` (persist explicitly and consistently)
- `Description`: optional, max 1000
- `DueDate`: nullable `DateOnly`
- `CreatedAtUtc`, `UpdatedAtUtc`: `DateTimeOffset` or another consistent UTC instant representation

### TaskItem

- `Id`: `Guid` primary key
- `WorkItemId`: required FK to WorkItem
- `Title`: required, max 120
- `Description`: optional, max 1000
- `Status`: `ToDo`/`InProgress`/`Done`
- `Priority`: `Low`/`Medium`/`High`
- `DueDate`: nullable `DateOnly`
- `CreatedAtUtc`, `UpdatedAtUtc`: UTC instants
- `CompletedAtUtc`: nullable UTC instant

### Milestone

- `Id`: `Guid` primary key
- `WorkItemId`: required FK to WorkItem
- `Title`: required, max 100
- `TargetDate`: required `DateOnly`
- `IsCompleted`: bool
- `CompletedAtUtc`: nullable UTC instant
- `CreatedAtUtc`: UTC instant

### Relationships and constraints

```text
ApplicationUser (Identity)
  1 ── * WorkItem  [OwnerId]
             1 ── * TaskItem    [WorkItemId]
             1 ── * Milestone   [WorkItemId]
```

Indexes: `WorkItem(OwnerId, CreatedAtUtc)`, `TaskItem(WorkItemId, Status)`, `TaskItem(DueDate)`, `Milestone(WorkItemId, TargetDate)` as guided by actual queries. Cascade delete only from an owned WorkItem to its children. Keep user deletion and account-data erasure policy explicit; never accidentally cascade another user's information.

**Supabase schema exposure:** Because the app accesses PostgreSQL directly through the backend and does not need Supabase's generated Data API, prefer a **private application schema** (e.g., `bitsprint`) not exposed to the Data API, or disable the Data API if not otherwise needed. Do not assume Supabase RLS automatically guards direct backend PostgreSQL connections: the application's server-side ownership checks are mandatory. If later exposing tables through the Data API, configure the relevant grants and RLS policies separately and test them.

## 8. Architectural layout

**Pattern:** A **layered modular monolith** deployed as **one ASP.NET Core 11 application**. This is intentionally not microservices and does not need a standalone REST API for Blazor UI-to-service calls. Organize code by responsibility without adding separate project assemblies until there is a demonstrated benefit.

**Layer responsibilities:**

1. **Presentation:** `Components/` Razor components, MudBlazor, form validation, dialogs, theme, and status controls. Components obtain the current user context, call application services, and show feedback. They do not directly own database/business rules.
2. **Application / business services:** `WorkItemService`, `TaskService`, `MilestoneService`, `DashboardService`, and a pure `UrgencyCalculator`. These validate requests, resolve ownership, coordinate persistence, and compute derived values.
3. **Domain/data model:** WorkItem, TaskItem, Milestone, enums and invariants; no implicit dependence on browser state.
4. **Infrastructure / persistence:** EF Core, Npgsql, `ApplicationDbContext`, migrations, ASP.NET Core Identity and secure app configuration.


```text
Browser
  ├─ MudBlazor UI (Blazor Interactive Server components)
  └─ Identity login/register/account pages (server-rendered as needed for cookies)
               │ HTTPS / SignalR
               ▼
ASP.NET Core 11 server
  ├─ ASP.NET Core Identity + authentication cookies
  ├─ Authorization / current-user service
  ├─ WorkItemService / TaskService / MilestoneService
  ├─ Dashboard query + urgency calculator
  └─ EF Core 11 + Npgsql (short-lived DbContexts)
               │ TLS PostgreSQL connection (server only)
               ▼
Supabase-hosted PostgreSQL
  ├─ Identity user/session-related tables
  ├─ WorkItems
  ├─ TaskItems
  └─ Milestones
```

**Database access:** Prefer an EF Core `IDbContextFactory<AppDbContext>` (or a documented short-lived per-operation context pattern) for Interactive Server application services; Identity may have its own EF integration. Never keep a DbContext alive for an entire Blazor circuit. The Supabase database connection string must stay on the server in secure configuration. Do not put the database password in Git, browser JavaScript, Razor markup, or `wwwroot`.

**Supabase connectivity:** Use Supabase's project-specific connection parameters. For persistent backends choose a direct connection if network IPv6 is available; otherwise use **session pooler** as the appropriate IPv4 alternative. Match SSL settings to the host and Supabase guidance. Avoid blindly selecting the transaction pooler for EF migrations and session-sensitive operations.

**Render-mode nuance:** The main app can be Interactive Server. Identity pages that set cookies can require **static server-side rendering**, even if the rest of the app uses interactive components. Follow the official Blazor Identity template rather than forcing all account pages to render interactively.

**Hosting nuance:** A Supabase project **does not host the .NET Blazor server**. Deploy BitSprint's ASP.NET Core application to a separate .NET-capable host that supports persistent interactive connections. GitHub Pages alone is not suitable for this app architecture.

### Why the architecture matches BitSprint

- **Interactive Server** fits secure data-backed forms and a Kanban board; Blazor component events use SignalR/WebSockets. A dropped connection can interrupt interactivity, so show a reconnect UI and do not present unpersisted edits as saved.
- **ASP.NET Core Identity** provides individual accounts. Identity pages that issue authentication cookies use **static SSR** when required by the template; protected workspace pages use Interactive Server.
- **Database-bound progress** persists between browser sessions and devices. The server queries by Identity user ID, not by browser-local task lists.
- **No separate REST API for MVP** is required. Add APIs later only if a distinct mobile/client integration needs them.
- **No long-running reminders in web process:** Render Free can sleep; a background timer in this process is not a reliable delivery mechanism.

## 9. Routing and screens

| Suggested route | Public / protected | Screen |
|---|---|---|
| `/` | Public | Short landing page, product description, log-in/register actions |
| `/Account/Register` and `/Account/Login` | Public authentication flow | Framework Identity pages; keep template conventions |
| `/app` | Protected | Dashboard, user's task totals, progress, due/overdue overview |
| `/app/work-items` | Protected | List, create, filter type, edit/delete Project/Assignment |
| `/app/work-items/{id}` | Protected, owner-only | WorkItem detail, board, tasks, milestones, progress |
| `/Account/Manage` | Protected | Built-in account management, subject to implemented template |

Use MudBlazor navigation/drawer, forms, tables/cards, chips, dialogs, progress indicators and snackbars. Provide responsive mobile layouts with an alternative to crowded side-by-side board columns (stack, tab, or horizontal scroll with clear affordances). Use `MudTheme`/theme tokens and limited custom CSS for distinctive, polished design; **not pure CSS as the primary component strategy**.

### Core journey

1. Register/login with email and password.
2. Create `CSIT321 Final Project` (Project).
3. Add `Design dashboard` (High priority, dated) and `Implement database` (Medium).
4. Change `Design dashboard` from To Do to In Progress to Done, using a button/dropdown.
5. Create `First working demo` milestone, set target date, mark complete.
6. Review dashboard, progress and urgency labels.
7. Log out, sign back in (including on another device); all changes remain.
8. Sign in as a second account; the first user's data cannot be read or modified.

## 10. Stretch-feature rules and acceptance criteria

These are **later-release requirements**. They must not block the mandatory MVP.

#### STRETCH-01 — Light/dark theme
- Include a visible theme toggle (e.g., in user navigation).
- MudBlazor components, dialogs, error states and charts (if any) maintain legible contrast in both themes.
- Persist preference in a user setting if cross-device consistency is implemented; otherwise explicitly document local-only persistence.
- Do not require a separate styling framework; limited custom CSS is permitted for branding and layout.

#### STRETCH-02 — Drag-and-drop board
- Use SortableJS or an equivalent library and **JS interop** to report a completed drop to Blazor; do not send continuous pointer events to the server.
- Only allow a move within a work item that the signed-in user owns.
- Use the same task-status service as the button/dropdown controls. Failed saves visibly restore the previous status.
- Keep keyboard-accessible non-drag status controls. Basic movement between columns matters more than custom ordering within each column.

#### STRETCH-03 — Calendar
- MVP extension shows at least one **month** view of the current user's task due dates and milestone target dates.
- Dates are interpreted consistently with Asia/Manila; missing due dates are omitted from dated calendar cells but remain in lists.
- Clicking an event opens the correct work item/task/milestone view; don't expose cross-account events.
- Calendar is read-only initially; editing from the calendar is optional.

#### STRETCH-04 — Recurring tasks
- A user can configure an eligible task template to recur daily, weekly, or monthly; an occurrence gets its own identity/status.
- Specify what happens to monthly dates that do not exist in shorter months and what counts as a missed occurrence before coding.
- Generate each scheduled occurrence **at most once**, even when a user reloads or multiple requests run. Use a uniqueness constraint or another idempotency strategy.
- Since the free hosting service can sleep, do not depend solely on an in-process timer. A simple first version may materialize due occurrences on authenticated user access; document this behavior.

#### STRETCH-05 — Reminders & notifications
- First version: non-spammy **in-app** notice list for upcoming and overdue unfinished tasks, derived from live data.
- Keep read/dismiss state only if a dedicated notification model is added; simple due/overdue indicators need no stored notification rows.
- Proactive email/push is a **separate future capability** requiring a reliable scheduled job, an email/push provider, opt-in preferences and rate/abuse controls. Free service limits must be verified; never assume a Render in-process timer executes during sleep.

## 11. Acceptance tests (must be written down and exercised)

- [ ] AUTH-01: Register with all four fields and see the permanence warning before submitting. Invalid aliases and case-insensitive duplicates of either identifier create no extra account. Passwords stay out of logs and plaintext storage. Verify email-only confirmation, failed-delivery recovery, and the account-neutral resend countdown.
- [ ] AUTH-02: Verify email-only password sign-in, passkeys including discoverable credentials, logout, and protected routes. After a verified email change, the new address supports sign-in and recovery and the username and Identity ID are preserved.
- [ ] AUTH-03: Two accounts have independent dashboards and work-item lists.
- [ ] AUTH-04: Account B cannot read, edit, or delete Account A's WorkItem via known/guessed ID.
- [ ] AUTH-05: Account B cannot access Account A's TaskItem/Milestone through child-resource operations.
- [ ] DATA-01: WorkItem CRUD persists after browser refresh, logout/login, and application restart.
- [ ] DATA-02: Task CRUD/status updates persist and aggregate counts update.
- [ ] DATA-03: Milestone CRUD/completion toggles persist.
- [ ] RULE-01: Low-priority overdue task and High-priority future task retain their independent labels.
- [ ] RULE-02: Due yesterday / today / +2 days / +5 days / no date / Done show correct urgency.
- [ ] RULE-03: Four tasks, one Done => 25%; zero tasks => 0%.
- [ ] RULE-04: Filtering/sorting works; undated tasks sort last when sorting by due date.
- [ ] VALID-01: Empty/oversized titles and invalid input rejected; delete requires confirmation.
- [ ] UI-01: Usable on mobile, keyboard navigation and accessible status controls.
- [ ] OPS-01: Database unavailable => readable error, not false success or leaked connection details.
- [ ] OPS-02: Git repository contains no connection strings, secrets or real user test data.

**Public launch acceptance:** repeat all security tests against deployed configuration; verify email confirmation/reset, HTTPS, anti-abuse controls, secret management, secure Data API settings, persistent cookie key ring, health checks, and reliable database backups/recovery.

## 12. Implementation timeline

**Start point:** November 28, 2026. **Submission:** December 11, 2026 (13 calendar days later). The schedule is ambitious; protect the core workflows.

December 8 is a no-class day and a development and finalization milestone. The replacement presentation date is pending. Dates use Asia/Manila.

| Dates | Priority deliverables |
|---|---|
| **Nov 28–29** | Inspect existing repo; .NET 11 build; add MudBlazor; establish Identity + Supabase PostgreSQL with EF Core 11; secure configuration; first migration and test login |
| **Nov 30–Dec 2** | WorkItem CRUD and owned task CRUD with reliable persistence |
| **Dec 3–4** | Kanban/status controls; priorities; urgency rules; filtering/sorting |
| **Dec 5** | Milestone CRUD + task progress and milestone count |
| **Dec 6** | Dashboard, empty/loading/error states, basic responsiveness |
| **Dec 7–8** | Rehearse the verified flow, complete available acceptance checks, and finalize the development candidate and evidence |
| **Dec 9–10** | Fix critical defects; README, screenshots, architecture and demo notes; private deployment trial only if secure |
| **Dec 11** | Course submission with verified core functionality |
| **After Dec 11 if needed** | Email-delivery/recovery readiness, security hardening, public hosting, polished public portfolio launch |

**Scope freeze rule:** Authentication + ownership + persistent CRUD + statuses/priority/urgency + milestones + dashboard take precedence over drag-and-drop, animations and advanced extras. A working secure app with fewer features is better than a polished app with leaked user data.

## 13. Development Workflow

1. **Establish a baseline.** Review the existing project files and Git status before making changes. Confirm .NET 11 SDK availability with `dotnet --list-sdks`, check the project's target framework, and run `dotnet build`. Preserve the existing project and Git history. Use a separate temporary directory for any comparison scaffolding.
2. **Set up the UI.** Follow the official MudBlazor documentation to register services and providers, load CSS and JavaScript, and configure the theme. Verify the setup with a working component.
3. **Configure persistence and authentication.** Check the existing Blazor Individual Accounts setup and verify that the EF Core 11 and Npgsql 11 provider packages are compatible with the project. Connect securely to a development Supabase PostgreSQL database, review and apply the schema migration there, and verify connectivity with a test query. Configure ASP.NET Core Identity to use PostgreSQL and test registration, sign-in, sign-out, and access to protected routes.
4. **Implement and test one feature at a time.** Resolve the current user on the server, filter workspace queries by ownership, and use short-lived DbContexts. Use two separate test accounts to verify that one account cannot access or change the other's records. Run the build and relevant acceptance checks for each change. Record what was verified and what remains unverified, including deployment and security checks.
5. **Review, commit, and document.** Review the diff and test results before committing each coherent change. Use Conventional Commit messages in the form `type(scope): summary`, with an optional scope. For example, `docs(spec): clarify development workflow`. Keep the README current with setup, run instructions, deployment status, screenshots, and known limitations. Record project decisions in `docs/`.

### Suggested repository structure (adapt, do not forcibly reorganize)

```text
BitSprint/
├── Components/
│   ├── Account/           # If generated by Identity template
│   ├── Layout/
│   ├── Pages/
│   └── Shared/
├── Data/
│   ├── ApplicationDbContext.cs
│   └── Migrations/
├── Models/
│   ├── WorkItem.cs
│   ├── TaskItem.cs
│   └── Milestone.cs
├── Services/
│   ├── WorkItemService.cs
│   ├── TaskService.cs
│   ├── MilestoneService.cs
│   └── DashboardService.cs
├── Tests/                 # Separate test project when feasible
├── wwwroot/
├── Program.cs
├── BitSprint.csproj
├── README.md
└── docs/
    └── BitSprint_Project_Specification_v2.md
```

### Environment/configuration contract

- `ConnectionStrings__DefaultConnection` (or an equivalent documented secret key): PostgreSQL connection string supplied via environment configuration / user-secrets, **not committed**.
- Development `dotnet user-secrets` or environment variables; production secret manager/environment variables.
- Separate development/test DB from production data when possible.
- Never share passwords, `.env` secrets, Identity signing/data-protection keys, or private connection URLs in screenshots or commits.
- Local account flows can use a development-only email sender; enable actual verification/reset before public registration.
- Do not expose PostgreSQL credentials or unrestricted database APIs to the browser.

## 14. Design and portfolio deliverables

- A professional-looking, cohesive MudBlazor interface: consistent navigation, card layouts, sensible typography, and usable light/dark contrast (dark mode optional).
- README with an authentic product explanation, feature set, architecture diagram, screenshots/GIF, environment setup (without secrets), test instructions, current deployment URL *once available*, and roadmap.
- Public commit history showing feature development, tests, and documentation—not one monolithic dump.
- Clear technical talking points: Interactive Server vs WebAssembly decision; Identity authorization; EF Core migrations; Supabase PostgreSQL; deadline-derived urgency; multi-user data isolation.
- A short demo workflow, sample/demo test accounts with non-sensitive test data, and a note on supported browsers.
- Optional CI: GitHub Actions `dotnet restore`, `dotnet build`, `dotnet test` when tests exist.

## 15. Free deployment plan and constraints

**Target:** Render **Free Web Service** for the single ASP.NET Core web process; Supabase **Free** for PostgreSQL. Use the default free HTTPS subdomain; no custom domain, trial credit, paid compute, paid database add-on, or paid email provider is a dependency.

- Deploy using a multi-stage **.NET 11 Dockerfile**, configured for the hosting provider's assigned port, HTTPS forwarded headers and production environment.
- Maintain a single application deployment unless scaling requirements justify changes. Render supports WebSocket connections, but the free service may **spin down after 15 minutes of inactivity** and resume on new traffic. Active WebSocket messages count toward activity under Render's 2026 behavior; verify again before deployment.
- Free-tier machines are not guaranteed to stay awake or preserve local files. Keep app data in Supabase and persist ASP.NET Core **Data Protection keys** across restarts using an explicitly assessed durable option. Do not write user secrets or database files to the ephemeral container filesystem.
- Supabase Free can **pause after roughly a week of low database activity**. Publish a realistic availability disclaimer; a portfolio demonstration on free tiers is not a high-availability production service.
- Verify resource quotas, supported container memory, database connection limits, email service limits, and any credit card requirements at setup. If there is no truly free feasible option for a capability, defer that capability rather than incurring costs.
- Database credentials stay in Render environment settings / local user-secrets, never in Git or `wwwroot`. Use PostgreSQL TLS; if the host cannot reach Supabase's IPv6-only direct endpoint, evaluate Supabase's **session-mode pooler** rather than buying an IPv4 add-on.
- Secure database privileges and Supabase's Data API. Server-side ownership checks remain mandatory even if an external API is disabled or RLS is configured.

**Public-release rule:** Public code and a public landing page can precede public signups. Do **not** invite people to store sensitive or important data until email verification/recovery, session security, authorization, persistent key configuration, basic monitoring, and backup/recovery have been tested. Do not promise 24/7 uptime on free tiers.

## 16. Release checklist and definition of done

### Course MVP (mandatory)

- [ ] Existing Git repository preserved; .NET 11 app builds and launches; no leaked secrets.
- [ ] MudBlazor is properly configured and responsive on narrow screens.
- [ ] Supabase PostgreSQL connection and reviewed PostgreSQL-specific migrations work.
- [ ] Two users can register/login/logout and cannot read or edit one another's work.
- [ ] WorkItem, task, and milestone CRUD work with server validation.
- [ ] Board statuses, priorities, urgency, filtering, progress, dashboard work.
- [ ] Completed items do not display overdue warning; Asia/Manila date tests pass.
- [ ] Refresh and re-login preserve all saved state.
- [ ] Build and relevant tests pass; README and demo instructions are complete.

### Public launch (separate, mandatory before general signups)

- [ ] Email verification, recovery and identity flows function using a real verified sender.
- [ ] Cookies, antiforgery, rate limits, authorization, audit logs and secure error handling reviewed.
- [ ] Data Protection keys are durable across restart; database restore/export plan tested.
- [ ] HTTPS and reverse-proxy headers correct; no secrets/PII in Git, logs or client scripts.
- [ ] Test public URLs on different devices and two separate accounts; review privacy and account-deletion workflow.
- [ ] Free quotas monitored and downtime disclaimer ready; deployment/rollback plan documented.

### Portfolio evidence (recommended)

- [ ] Clear README with screenshots, architecture and a feature-status matrix.
- [ ] Public source branch contains only sanitized configuration and example environment settings.
- [ ] Meaningful commit history and sample demo data that is not real student data.
- [ ] Demonstrate trade-offs: Interactive Server, Identity security, PostgreSQL migrations, derived urgency, and free-tier deployment.

## 17. Reference documentation (reviewed November 28, 2026)

- .NET official support policy: https://dotnet.microsoft.com/en-us/platform/support/policy
- Microsoft: Blazor authentication and authorization: https://learn.microsoft.com/en-us/aspnet/core/security/blazor
- Microsoft: Blazor render modes / Identity static SSR: https://learn.microsoft.com/en-us/aspnet/core/blazor/components/render-modes
- MudBlazor installation: https://mudblazor.com/getting-started/installation
- Supabase PostgreSQL connections: https://supabase.com/docs/guides/database/connecting-to-postgres
- Supabase securing Data API: https://supabase.com/docs/guides/api/securing-your-api
- Npgsql EF Core provider on NuGet: https://www.nuget.org/packages/Npgsql.EntityFrameworkCore.PostgreSQL
- .NET 11 release announcement: https://devblogs.microsoft.com/dotnet/announcing-dotnet-11/
- Render free service conditions: https://render.com/docs/free
- Supabase Free project pausing: https://supabase.com/docs/guides/platform/free-project-pausing

## 18. Scope / decision log

| Decision | Outcome |
|---|---|
| Are we required to consult the classmate who proposed BitSprint? | No; developer-led requirements, optional consultation |
| Primary users | Students; flexible enough for individual personal projects |
| Does the app have accounts? | **Yes — required**; credentials and individual ownership via ASP.NET Core Identity |
| How do email and username work? | Approved December 3, 2026. Registration requires both and warns that the 3–24 character username is permanent. Password sign-in, verification, and recovery use email. Both identifiers are independently unique with case-insensitive matching. A verified email change preserves the alias and ID. Passkeys, including discoverable credentials, remain supported. External sign-in and collaboration stay outside the MVP. |
| How are confirmation retries handled? | Approved December 3, 2026. Use the shared 60-second in-memory limit in the single-instance MVP, an account-neutral browser countdown, and email-only links. Preserve saved-account recovery after delivery failure and resolve uncertain saves before retrying. |
| When is the course presentation? | December 8 is a no-class development and finalization milestone. The replacement presentation date is pending. December 11 remains the submission target. |
| How is progress saved? | PostgreSQL records linked to owner ID, not temporary browser state |
| Project/assignment design | One WorkItem model with a `Type` field |
| Project vs. Assignment task hierarchy (Option A) | Approved December 7, 2026. **Projects** (`WorkItemType.Project`) hold child `TaskItem`s and expose `"Create Task"` inside the Project detail view; **Assignments** (`WorkItemType.Assignment`) remain standalone deliverables with no nested tasks. Server-side validation and UI restrict `TaskItem` operations to owned Projects only. |
| Milestone hierarchy (Option A extended to Milestones) | Approved December 7, 2026 (Feature 004 clarification). Milestones belong only to **Projects** (`WorkItemType.Project`) and appear inside the Project detail view. **Assignments** expose no milestone UI and the server rejects milestone writes that target them. A Project cannot change to an Assignment while it has tasks or milestones. Milestone completion counts stay separate from the task percentage. For Assignments, this replaces the "common task/milestone features" wording in §6 rule 4. |
| Is drag-and-drop required for course MVP? | No; status-changing controls required, drag-and-drop stretch |
| Are all five extras accepted? | Yes as **stretch goals**, not mandatory for Dec 11 |
| Must hosting remain free? | Yes; use free-tier services only, no paid add-ons |
| Which provider supplies production account email? | Approved December 8, 2026. Feature 007 uses Gmail API over HTTPS with OAuth on Render Free. Keep Mailpit for Development. Complete controlled real-inbox acceptance before deploying the release from main. |
| Does public access happen automatically on Dec 11? | No; security and email/account-recovery gates must pass first |
| Should the repo be reinitialized? | No; preserve the existing Blazor + Identity project and Git history |

**Final decision:** BitSprint is a multi-user, student-first task and milestone manager built as a **.NET 11 Blazor Interactive Server + MudBlazor layered modular monolith** with **ASP.NET Core Identity** and **Supabase PostgreSQL**. Complete the core course MVP by **December 11, 2026**, then ship the five approved stretch goals if time permits and open public registration only when production readiness is verified.
