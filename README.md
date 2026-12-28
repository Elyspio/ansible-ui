# Ansible UI

Launch and monitor Ansible playbooks from a read-only Git publication. The Linux runner on the Rebond initiates HTTPS connections to the API. Only the Rebond has managed-host SSH and Vault access. The API signs Run requests for the configured Keycloak operator. MongoDB coordinates delivery and stores history. Redis distributes SignalR events between replicas.

**Breaking deployment change.** Follow the [runner setup and cutover guide](deploy/runner/README.md) before upgrading. The API no longer executes SSH commands. Draft editing and execution have been removed. Export pending edits first. Previous Runs remain readable. Historical Draft Runs cannot be repeated.

Optional [scheduled runs](deploy/runner/README.md#scheduled-runs) use a separate service identity. Open **Schedules** to create, edit or delete them with a passkey enrolled on the Rebond, pause them and inspect recent runs.

See the [design and trust boundaries](docs/runner-prive.md).

## Configuration

OIDC is mandatory. Kubernetes must inject backend `Auth__Authority` and `Auth__Audience`,
and deploy a frontend `conf.js` with `oauth.authority` and `oauth.client_id`.

Frontend (`public/conf.js`, replaced at deploy time):

```js
window.ansibleUi = {
  config: {
    endpoints: { core: "" },
    oauth: {
      authority: "https://sso.example.lan/realms/main",
      client_id: "ansible-ui",
    },
  },
};
```

## Contributing

Development happens in a private repository. The public repository receives a signed copy after every successful build, so pull requests cannot be merged there. Use issues instead.

## Development

Requirements: .NET 11 SDK, pnpm, Docker (for Aspire containers).

```bash
cd back
dotnet run --project AnsibleUi.AppHost
```

Aspire starts MongoDB, Redis, local Keycloak, the API and the Vite dev server (front on
http://localhost:5173). Add `-- --ApiReplicas 2` to run two API replicas, as in Kubernetes: they
coordinate through MongoDB (Run queue and repository state) and Redis (SignalR backplane,
`ConnectionStrings:Redis`). Configure the separate runner and its signing credentials to enable execution. Sign in with `user` / `password`. Standalone `pnpm dev` does not provide
an authenticated application.

### Local worker

AppHost creates development-only signing material and a token under the current user's LocalApplicationData directory in `ansible-ui/dev`. Use a disposable Linux environment with a localhost-only inventory. Follow [runner setup](deploy/runner/README.md) using the generated `public.pem` and `token`. Keep `sign.pem` on the API side. Set Audience to `local-dev`, Issuer to `http://localhost:8080/realms/ansible-ui` and Subject to the imported user ID in the realm file. Use the local API endpoint from Aspire with `/api/runner/` appended. Plain HTTP is supported on loopback only. Configure the Git checkout, reviewed SHA, journal and allowlists before starting the runner. For a self-contained alternative use the isolated Docker test in the setup guide.

The solution includes Docker-backed Keycloak browser tests. Build the solution and install Playwright Chromium before testing. To run just the integration suite use

```bash
cd back/AnsibleUi.E2E
pwsh bin/Debug/net11.0/playwright.ps1 install chromium
dotnet test
```
