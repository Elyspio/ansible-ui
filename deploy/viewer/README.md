# Blue-green SPA

Deploy only the SPA alongside the existing Ansible UI ingress. Argo Rollouts
manages two static services. The existing Deployment continues to own the API,
SignalR, runtime configuration and all Run scheduling. The preview shares live
data and permissions. Never launch a Run as a smoke test.

Requires BuildKit, Helm, Argo Rollouts and Traefik v3 with TLS terminated at the
upstream proxy. Set `$domain`, `$registry` (image repository without tag),
`$pullSecret`, and `$current` (running application image) in PowerShell.

On first install, seed blue from the existing SPA. Argo automatically promotes
its very first revision. Leave serveActive off until the candidate is approved.

```powershell
$blueTag = "blue-$(Get-Date -Format yyyyMMddHHmmss)"
$blue = "${registry}:$blueTag"
docker build --build-context "www=docker-image://$current" --build-arg WEB_ROOT=/app/wwwroot -t $blue deploy/static
docker push $blue
helm install ansible-ui-front deploy/viewer -n apps --server-side=false --set "host=$domain,repository=$registry,front.tag=$blueTag,pullSecret=$pullSecret"
kubectl wait -n apps rollout/ansible-ui-front --for=jsonpath='{.status.phase}'=Healthy --timeout=3m
```

## Update

Argo CD then owns the release: never run Helm on it again. For each candidate,
publish an image with a new tag, set `front.tag` in the release file and merge.

Wait for Paused. Visit HTTPS path `/__preview` in a separate browser profile.
The host-only cookie selects the preview across tabs for two hours.
Visit `/__active` to clear it. Check the entry bundle, login, and API responses.

Only after approval, run `kubectl argo rollouts promote ansible-ui-front -n apps`
and wait for Healthy. On first promotion, set `serveActive: true` in the values
file. For a rejected preview, run `kubectl argo rollouts abort ansible-ui-front -n apps`
and restore the previous tag. Setting `serveActive: false` restores the original
SPA ingress. Keep the underlying application compatible with the SPA.
