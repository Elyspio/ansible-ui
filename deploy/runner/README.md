# Private Rebond setup

Use one Linux worker per API/database. Install .NET 11 ASP.NET Core runtime, Git, OpenSSH client, Ansible Core, standard GNU tools and any dependencies of the approved playbooks. Publish with `dotnet publish back/AnsibleUi.Runner -c Release -o ./out` and install the output as root-owned files in `/opt/ansible-ui-runner`. Create a dedicated system user and group named `ansible-runner` with home `/var/lib/ansible-ui-runner`. Install the example config as `/etc/ansible-ui-runner/config.json` and the unit under `/etc/systemd/system`. Keep config and the verification key root-owned and readable by the worker.

## Provision trust outside MongoDB

Generate a P-256 signing key with the platform secret manager or OpenSSL on a trusted machine. Keep only the public key on the Rebond. Distribute the private key to the API replicas as a mounted secret. Generate a separate random runner token. These commands create new files in a private, empty directory.

```sh
umask 077
openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out signing-private.pem
openssl pkey -in signing-private.pem -pubout -out signing-public.pem
openssl rand -hex 32 | tr -d '\n' > token
sha256sum token
```

Install the raw token at `/etc/ansible-ui-runner/token` (root only). Use the hex digest in API configuration. The runner sends the token in X-Runner-Token. Redact this header at ingress and in telemetry. Serve only /api/runner/* on the internal runner endpoint, restrict it to the Rebond and allow at least 45 seconds for HTTP requests. Install the trusted CA first. No TLS bypass is provided. Plain HTTP is permitted only on loopback for tests.

Set these API environment variables on every replica.

- Auth__Authority and Auth__Audience for JWT validation.
- Runner__Subject equal to the exact Keycloak sub. Runner__Audience identifies this installation and policy version. Change it on both ends when invalidating outstanding orders.
- Runner__TokenSha256 and Runner__SigningKeyPath pointing respectively to the hex digest and mounted private PEM path.
- ConnectionStrings__MongoDB and, for multiple replicas, ConnectionStrings__Redis.

Match Issuer, Subject and Audience in the local config. Pin the full reviewed Git commit in ApprovedRevision. Later revisions follow [Approve new revisions](#approve-new-revisions). Publish only a dedicated clean checkout. The adapter resets tracked files to the configured branch. Keep secrets outside Git and the checkout. Supply SSH identities and known_hosts under the service home, read-only Git permissions and a Vault password file outside the checkout. Check dependencies and delegated tasks on each revision. An empty string in AllowedLimits explicitly permits the whole inventory. Limit is a literal list of approved Ansible patterns. Diff defaults to disabled.

## Scheduled runs

Schedules are off by default. With a [passkey enrolled](#approve-new-revisions) on the Rebond, create, edit and delete them in **Schedules**. The browser signs the exact change for the version of the schedules it displays. The API only relays it. The worker verifies the passkey, then accepts only an allowed playbook and an allowed target. It applies the change between two Runs. A signature expires after 10 minutes and works once.

Changes are kept in the schedules table of the journal, with their source. The configuration can also define initial schedules in this optional top-level section. Use an allowed playbook and target, then restart the worker.

```json
{
  "Schedules": [
    {
      "Id": "apt-audit",
      "Playbook": "playbooks/apt-audit.yml",
      "Limit": "web",
      "EveryHours": 1,
      "OffsetMinutes": 5,
      "TimeoutMinutes": 20
    }
  ]
}
```

- Changing this section overrides every change made in the UI. Restarting with the same section keeps them. Removing the Approval section and restarting cancels them for good, like approved revisions.
- Adding a profile authorizes automatic execution immediately, including the current slot if still open. Use unique lowercase IDs (letters, digits, hyphens and underscores). Keep IDs stable for history and pause state. A schedule follows the revision approved on the Rebond. Approving a revision, even automatically because no watched path changed, therefore changes what the next slot executes. While a revision awaits approval, no slot starts.
- Slots start at the Unix epoch plus the offset, every 1 to 744 hours in UTC. The offset must fit in the interval. The example runs at five minutes past each hour. Keep clocks synchronized. Set a timeout of 1 to 1440 minutes and stagger long jobs. A single worker polls between runs, so a busy worker can miss slots. Only the current slot can start, within 30 minutes and before manifest expiration.
- The worker requests a signed Run as `ansible-ui:scheduler` using its existing HTTPS channel. The worker checks the signed profile ID, deterministic Run ID, target, playbook and revision locally before execution. Preserve the journal. Editing a profile changes its Run ID and may trigger another execution during the same window.
- In **Schedules**, pause prevents future submissions. Cancel queued or running work separately. A database writer can change the pause flag. For hard revocation delete the schedule. A schedule created later under the same name is not paused. **Run now** opens the ordinary operator dialog with the target prefilled. The manual run uses the current publication and manual execution policy.
- The page warns when there is no success in two intervals. Monitor the page or add external monitoring for unattended alerts. Scheduled Run records and output expire in MongoDB 90 days after completion. Manual history and consumed IDs in SQLite are unaffected.

## Cutover and recovery

1. Export outstanding edits, freeze submissions, drain existing jobs and stop every old API consumer. Keep a database backup. Old historical Runs remain readable. Old queued requests must be resubmitted.
2. Remove the cluster SSH key on the Rebond, close existing connections and delete the SSH and Forge credentials from deployment configuration. Deny new cluster connections to the Rebond. Check human recovery access.
3. Deploy the new API and frontend. Install the unit, reload systemd and start it on a lab target. Validate the status, published inventory, cancellation and logs before enabling production playbooks.
4. Retain the SQLite database across restarts. It stores consumed IDs and unacknowledged output. A crash marks unfinished local work Interrupted. Review remote side effects before repeating. Never clone the worker with its identity or roll back its journal. If the journal is lost, stop the service, invalidate outstanding jobs by rotating audience and credentials, and reconcile manually.
5. The runner polls over HTTPS, publishes tracked files and filtered facts, and resumes delivery after API outages. Review every tracked file for secrets. Vault ciphertext is omitted for detected Vault files. Use Ansible no_log on sensitive tasks. The runner caps output at two million characters. The API rejects serialized publications larger than 15 MiB before the MongoDB document limit. Updates to the external Helm chart, DNS, CA trust and firewall are separate deployment operations.

All human endpoints and SignalR require the configured operator, including inventory and history. Restart the API replicas after rotating credentials. The API signs the exact JSON bytes of a manifest valid for 30 minutes by default. Runner__LifetimeMinutes accepts 1 to 60. Time in the queue counts toward expiration. Review and resubmit expired work. This protects the worker against a database-only writer. It cannot prove a human approved the command if the API signing key is compromised. Keycloak passkey login and optional per-Run WebAuthn approval are distinct. See the [design](../../docs/runner-prive.md).

## Legacy API cutover

Deploy the candidate API with the Helm chart in `deploy/runner/api` alongside the legacy API. Use a distinct release name, the same host as the SPA, and a dedicated Secret containing `appsettings.docker.json`, `conf.js` and `sign.pem`. Set Runner__SigningKeyPath in the JSON as Runner.SigningKeyPath with value `/run/runner/sign.pem`. Do not copy SSH or Forge credentials. Set repository, api.tag, pullSecret, secret and caConfigMap. Keep one replica unless redisSecret names an existing Secret with the key ConnectionStrings__Redis. Restart the API after changing that Secret.

Set `otel.endpoint` to the collector's OTLP gRPC URL to export API telemetry under service name `ansible-ui`. Leave it empty to omit both telemetry environment variables. Verify with a recent API request. Health probes are excluded from tracing.

For a legacy cutover with active=false the candidate receives the runner endpoint and requests marked Canary: true for API, SignalR and configuration. For ongoing PR previews keep active=true and enable canary.enabled with a separate canary.secret. Both slots share the database. The shared Canary slot never receives worker traffic. The worker reports its heartbeat every 15 seconds independently of Git publication. A gap exceeding 45 seconds is flagged in the sidebar. This indicates API contact, not successful playbook execution. Check the preview and both queues before promotion. Freeze submissions, drain the previous API, set active=true, promote the matching frontend via Argo and stop the retired API. For rollback first drain the new queue and stop the worker. Restore the legacy API, switch the route back and restore the previous SPA image. Keep the two queues separate.

## Approve new revisions

The worker only uses a revision approved on the Rebond. ApprovedRevision is the starting point. The optional Approval section of the local config lets the operator approve later revisions from the UI with a passkey. Without that section the pin alone decides, no change is sent to the API and earlier approvals are cancelled: update ApprovedRevision and restart the service after each review.

While a revision awaits approval, the UI shows its commits and diff, keeps the previous publication readable and refuses new Runs. The worker, not the API, verifies the passkey: signature, exact origin, relying party, user verification and a challenge bound to the exact commit and diff. The frontend also checks that binding before showing the changes. A challenge is valid for 10 minutes and once. Restarting the worker cancels it. If upstream moves before the approval, the new revision needs its own.

Enrol a passkey:

1. Set RelyingPartyId to the hostname of the UI and Origin to its exact HTTPS origin, without a trailing slash.
2. In the UI, select the key icon next to the synchronize icon and create the passkey. The browser must trust the certificate of the UI.
3. Add the displayed entry to Approval.Credentials on the Rebond and restart the service. Do this only when you trust the API and the frontend: they could display another key.

To revoke a passkey, delete its entry and restart. Revisions it already approved stay approved. ECDSA P-256 and RSA keys are accepted. The signature counter is ignored because synced passkeys keep it at zero.

WatchedPaths lists files or directories relative to the repository root. The worker approves a revision by itself when none of them changed since the last approved revision. A change to the root `.gitmodules`, or to a `.gitattributes` in a parent directory of a watched path, also needs approval. List every path the allowed playbooks read, including targets of symlinks and relative paths outside the Ansible directory. Leave the list empty to approve every revision by hand.

The diff covers the watched paths and is stored in MongoDB until the next publication. It can show files outside the Ansible directory, so check them for secrets. Full lines of Vault ciphertext are masked and long diffs are truncated with a warning.

Approvals are kept in the approvals table of the journal, with their source. Changing ApprovedRevision overrides them. Restarting with the value already configured does not: to cancel later approvals in that case, remove the Approval section and restart. They stay cancelled if you restore it. A compromised frontend could show a false diff before you sign. If you suspect it, review in the forge and set ApprovedRevision by hand.

The same passkeys sign changes of the [schedules](#scheduled-runs). Revoking a passkey keeps the schedules it signed.

Upgrade the API before the worker, which needs the new endpoints.

## Polling and recovery behavior

HTTP 409 with `Git revision pending approval` on a new Run means the last remote revision reported by the worker is not approved. Heartbeats still succeed and the previous publication stays readable. [Approve the revision](#approve-new-revisions). Refresh alone cannot approve it.

The worker checks the approved Git revision and republishes every two minutes. It reuses the inventory, facts and files for up to 20 minutes for the same revision, preserving the original host check times. An explicit refresh requests a fresh collection. Failed publications retry after 30, 60, 120, 240 and then 480 seconds. Refresh requests cannot bypass that delay. Previously signed jobs can still be acquired and must pass all local checks.

A network outage leaves local execution running. An explicit terminal receipt, including one for an attempt missing after database recovery, stops the local process. The journal keeps output until the process exits and its output streams finish. Check remote effects before resubmitting.

## Recover a stranded reservation

A stale contact alone cannot establish that Ansible stopped. First isolate the old worker, disable automatic restarts and confirm no playbook or remote task remains active. Prefer restoring the original journal and letting the worker deliver its result. If that is impossible, back up MongoDB and record the affected Run and Attempt. Rotate the audience before replacing a lost journal. In mongosh select the application database and inspect the active document.

```js
db.runner_runs_v2.find({active:true}, {attempt:1,status:1,lastContact:1,playbook:1})
```

After verifying the exact IDs and stopping all workers, release only the reviewed attempt. A zero match requires fresh investigation.

```js
db.runner_runs_v2.updateOne(
  {_id:UUID("<run-id>"), attempt:UUID("<attempt-id>"), active:true,
   status:{$in:["Queued","Running"]}, lastContact:{$lt:new Date(Date.now()-300000)}},
  {$set:{active:false,status:"Interrupted",exitCode:-3,finishedAt:new Date()}}
)
```

Check the remote effects before submitting replacement work. Restart a single worker. Never reset a consumed ID to Queued.

## Isolated restart test

Run from the repository root with Docker and the .NET 11 SDK. Use a clean checkout without local appsettings or credentials. The test uses an ephemeral issuer and keys, an isolated MongoDB container, a local Git repository and a real localhost playbook. It kills the API during execution, then verifies delivery of the final recap after recovery. It also checks user cancellation and SIGTERM followed by worker recovery.

```bash
set -eu
lab=$(mktemp -d)
dotnet publish back/AnsibleUi.Web -o "$lab/api"
dotnet publish back/AnsibleUi.Runner -o "$lab/runner"
docker build -t ansible-runner-smoke deploy/runner/test
mongo=$(docker run --rm -d --network none mongo:8.0)
trap 'docker stop "$mongo"' EXIT
docker run --rm --network "container:$mongo" -v "$lab:/lab:ro" ansible-runner-smoke
```
