# Ansible UI

Launch and monitor Ansible playbooks from a read-only Git publication. The Linux runner on the Rebond initiates HTTPS connections to the API. Only the Rebond has managed-host SSH and Vault access. The API signs Run requests for the configured Keycloak operator. MongoDB coordinates delivery and stores history. Redis distributes SignalR events between replicas.

**Breaking deployment change.** Follow the [runner setup and cutover guide](deploy/runner/README.md) before upgrading. The API no longer executes SSH commands. Draft editing and execution have been removed. Export pending edits first. Previous Runs remain readable. Historical Draft Runs cannot be repeated.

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

Run Docker-backed Keycloak browser tests separately after installing Playwright Chromium:

```bash
cd back/AnsibleUi.E2E
pwsh bin/Debug/net11.0/playwright.ps1 install chromium
dotnet test
```
