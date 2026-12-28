# AGENTS.md

Guidance for coding agents working in this repository.

## Agent rules

- Always use the `caveman` skill unless the user asks for another style.
- Use subagents only when the user explicitly requests delegation or parallel agent work.
- Preserve unrelated work in a dirty worktree. Never discard or rewrite user changes to make a task easier.
- Prefer source code, tests, and `README.md` over old prose. `CLAUDE.md` delegates to this file.

## Product and repository map

Ansible UI lets one Keycloak operator launch signed Runs from a read-only Git publication. A Rebond is the private Linux machine running the pull worker. A Publication contains the approved revision, playbook list, inventory and filtered files. A Brouillon is historical metadata only. Never repeat or execute a draft.

- `back/AnsibleUi.Web` hosts REST, authentication, startup validation and manifest signing.
- `AnsibleUi.Core` contains RunLauncher, RunnerDelivery and RecapParser. Keep controllers thin.
- `AnsibleUi.Abstractions` defines shared models, the protocol and ports.
- `AnsibleUi.Adapters.MongoDB` owns publication storage, history and atomic queue operations.
- `AnsibleUi.Sockets` broadcasts status and sequenced output over SignalR.
- `AnsibleUi.Runner` owns SQLite, policy checks and execution. Only the worker uses Adapters.Git and Adapters.Ansible.
- `AnsibleUi.AppHost` orchestrates development. ServiceDefaults provides shared hosting configuration.
- `front/` contains the React SPA. `deploy/build/` builds the API and SPA locally; `deploy/ci/` builds the published images. `deploy/runner/` holds provisioning instructions, the systemd unit and isolated Linux test.

## Development commands

Requirements: .NET 11 SDK, pnpm 12, and Docker for Aspire services. Node 26 matches container build.

Start complete local stack from `root/`:

```bash
aspire run
```

Aspire starts MongoDB, Redis, Keycloak, API, and Vite. `aspire run -- --ApiReplicas 2` runs two API replicas. Frontend is fixed at `http://localhost:5173`; Keycloak is fixed at `http://localhost:8080`. Local realm, client, and `user` / `password` user come from `back/AnsibleUi.AppHost/Realms/ansible-ui-realm.json`. Standalone `pnpm dev` proxies API and hubs but does not start authenticated backend services.

AppHost generates development credentials. For execution, follow the local runner instructions in README.md.

Backend commands from repository root:

```bash
dotnet build back/AnsibleUi.slnx
dotnet test --solution back/AnsibleUi.slnx
dotnet test --project back/AnsibleUi.Runner.Tests/AnsibleUi.Runner.Tests.csproj
dotnet test --project back/AnsibleUi.Adapters.Tests/AnsibleUi.Adapters.Tests.csproj
```

`AnsibleUi.E2E` is included in `AnsibleUi.slnx`. It needs Docker and Playwright Chromium. The CI runs it without `KeycloakE2ETests`, with `E2E_LOCAL_SERVERS=true`: the tests then start `mongod` and `redis-server` instead of containers.

```bash
dotnet build back/AnsibleUi.E2E/AnsibleUi.E2E.csproj
pwsh back/AnsibleUi.E2E/bin/Debug/net11.0/playwright.ps1 install chromium
dotnet test --project back/AnsibleUi.E2E/AnsibleUi.E2E.csproj
```

Frontend commands from `front/`:

```bash
pnpm install --frozen-lockfile
pnpm dev
pnpm build
pnpm check
pnpm fmt
pnpm lint
pnpm test
pnpm test:e2e
```

`pnpm check` runs `vp check`: Oxfmt, Oxlint with type-aware rules, and full TypeScript type check. It does not mutate files; `pnpm fmt` formats and `pnpm vp check --fix` applies fixes. Review resulting diff. Keep `front/package.json`, `front/pnpm-lock.yaml`, and catalog entries in `front/pnpm-workspace.yaml` consistent when dependencies change.

## Backend architecture and invariants

### Execution and recovery

- The Rebond initiates HTTPS requests. Keep managed-host credentials and Vault access off API replicas. Never accept arbitrary scripts, environment variables, extra arguments or checkout paths from a job.
- The API signs exact manifest bytes after operator and publication checks. The worker verifies signature, identity, audience, issuer, expiration, pinned Git revision, allowed playbooks and limits before execution. Use ArgumentList for ansible-playbook. Only local Git and inventory adapters construct POSIX scripts. Quote every interpolated argument.
- RevisionGate decides on the Rebond which upstream revision may be used. The API only relays the pending request and the WebAuthn proof: never let it approve a revision, supply a passkey or choose watched paths. Changing ApprovedRevision overrides stored approvals.
- ScheduleGate decides on the Rebond which schedules exist. The API only relays a change signed with a passkey for the current version. Never let it create, alter or keep a schedule by itself. Changing Schedules in the local config overrides stored changes. A schedule has no revision of its own: the worker checks its Runs against the approved revision like any other.
- RunLauncher submits and requests cancellation. A unique partial MongoDB index permits one active reservation. Only a successful atomic Start for the same Run and Attempt grants execution. Never infer permission from Running or from a heartbeat.
- Persist the Run ID in SQLite before starting. Never replay a consumed ID. Sequence numbers count fragments. Retry batches from the server cursor, parse recap on completion and keep consumed IDs after acknowledgement. Abort reconciles an abandoned attempt even when sequence numbers diverge.
- Losing the API leaves Ansible executing locally. Stopping the worker interrupts the Run. Never clear a reservation on a timer alone. Follow the recovery procedure in deploy/runner/README.md.
- Redis connects API replicas. SignalR runChanged, runOutput, repositoryChanged and repositoryStatusChanged are best effort. Recover missing output over REST. A broadcast never delays a request: an unreachable Redis holds each message for seconds.
- A stopping API replica ends the long poll of the worker at once. Keep long requests aware of ApplicationStopping. The worker repeats a Start whose replica died; the atomic Start still grants execution once, and the revision is checked again before each repetition.
- The browser chooses the Run id and keeps it when the operator retries. RunLauncher returns the Run already queued under that id only for the same signed subject and settings. Never generate a new id for a retry.
- Keep AbortOnConnectFail true for Redis: SignalR subscribes once, and an instance that starts during an outage would otherwise send without ever receiving.

## Frontend architecture and invariants

- Use `@/` alias for `front/src` imports.
- Put feature UI under `src/view/<feature>/`; keep transport, auth, runtime config, and shared data logic under `src/core` or `src/config`.
- Use shared Axios client in `core/api/client.ts`. AuthProvider owns bearer token injection.
- Keep server-state calls in TanStack Query hooks. Add query keys to centralized `qk` object and invalidate/update them from mutations and realtime handlers.
- Keep one shared SignalR connection from `core/signalr/connection.ts`. Do not create hub connections inside components.
- Preserve desired Run group membership and serialized Watch/Unwatch calls. This handles React StrictMode double effects and reconnects. The connection retries as long as something subscribes; reload data that events keep fresh through `onRecovered`.
- REST Run detail is authoritative persisted output; SignalR adds live chunks only.
- `VITE_OIDC_AUTHORITY` and `VITE_OIDC_CLIENT_ID` override `window.ansibleUi.config.oauth` for Aspire development.
- `endpoints.core` defaults to same origin. Vite proxies `/api` and `/hubs`; production API serves built SPA from `wwwroot`.
- Runtime config errors must fail visibly. Do not silently invent auth defaults.
- Frontend `Run`, Inventory, repository status, historical draft metadata, and file types mirror backend JSON. Change both sides together.
- Monaco loads lazily through `view/editor/LazyCodeEditor`; keep it out of the main chunk. It is bundled (no CDN). Ansible YAML schemas are fetched at runtime from a pinned ansible-lint commit because they are GPL-3.0; do not vendor them. `monaco-editor` stays pinned to `~0.52.2`: monaco-yaml's worker manager breaks on the 0.53+ `createWebWorker` API. Workers load through local re-export entries (`workers.*.ts?worker`) because Vite's dep optimizer breaks `?worker` imports of `node_modules` paths.

## Configuration

Environment-specific values must stay out of source. Relevant sections:

- API `Auth` requires Authority and Audience. `Runner` requires Subject, Audience, TokenSha256 and SigningKeyPath. LifetimeMinutes defaults to 30 and accepts 1 through 60.
- Local worker settings live outside the checkout. See deploy/runner for the approved revision, approval passkeys and watched paths, trust files, policy and journal.
- `Cors:AllowedOrigins`
- `ConnectionStrings:MongoDB`
- `ConnectionStrings:Redis`: optional SignalR backplane, required with more than one replica; Sentinel through `serviceName=<master>`

API loads normal ASP.NET configuration plus optional `appsettings.docker.json` and gitignored `appsettings.Local.json`. Prefer environment variables or mounted secrets in deployment. Options validate at startup; keep new required options covered by startup validation tests.

Frontend runtime config comes from `front/public/conf.js`, replaced during deployment. Redirect URI, post-logout URI, response type, and scope receive safe defaults in `src/config/runtime.ts`.

## Testing expectations

- Backend tests use xUnit v3 on Microsoft Testing Platform with Shouldly assertions (`actual.ShouldBe(expected)`), not xUnit `Assert`. String `ShouldContain` is case-insensitive by default; pass `Case.Sensitive` when asserting generated scripts.
- Extend AnsibleUi.Runner.Tests for policy and journal changes, AnsibleUi.E2E for MongoDB delivery, authentication and recovery.
- Git/Ansible command or POSIX quoting changes: extend `AnsibleUi.Adapters.Tests` and assert generated scripts precisely.
- Runtime frontend config changes: extend `front/src/config/runtime.test.ts`.
- Auth startup or local sign-in changes: run explicit `AnsibleUi.E2E` tests when Docker and Chromium are available.
- UI data-flow changes: run `pnpm check`, `pnpm test`, and `pnpm build`.
- Backend changes: run affected tests plus `dotnet build back/AnsibleUi.slnx`.
- Bug fixes should gain a focused regression test when practical.

Do not require a real Rebond, Git forge, managed host, or SSH key in unit tests. Test command construction through fake `IRemoteCommandExecutor` implementations.

## Code style

- `.editorconfig` is authoritative: UTF-8, LF, final newline, tabs at width 4. Markdown and YAML use spaces; YAML uses 2 spaces.
- C# has nullable reference types and implicit usings enabled. Follow existing file-scoped namespaces, primary constructors, records, async APIs, and cancellation-token propagation.
- TypeScript is strict. Prefer typed API boundaries and existing React hooks over ad hoc fetch/effect state.
- Comments should explain concurrency, security, or design constraints, not restate code.
- Product UI text is currently English; architecture uses defined French domain terms.

## Deployment cautions

`deploy/build/dockerfile` builds frontend with Node 26 and pnpm 12.5.1, publishes API with .NET 11, copies SPA into `wwwroot`, and runs one container on port 4000.

The private Forgejo repository is the source: open pull requests there. Its CI publishes the images and a filtered copy on GitHub. Production follows `deploy/environments/prod/release.json` through Argo CD, as described in `deploy/README.md`; these files are absent from the public copy. Change the release file or promote a Rollout only when user explicitly asks to deploy. Never run Helm against the production releases. A new file outside `back/` and `front/src/` is published only if `.forgejo/sync/export.mjs` lists it. Supply the mounted API signing key and runner configuration separately. Never commit development trust files.
