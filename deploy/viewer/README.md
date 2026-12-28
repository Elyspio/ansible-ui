# SPA delivery

Argo Rollouts switches the active SPA between merged releases. The first release is promoted automatically. Set serveActive to true to serve normal requests and front.autoPromote to true to promote subsequent revisions after readiness. Keep the two Service selectors under Rollouts control.

For PRs the API chart can expose a shared Canary slot. The API image includes its matching SPA. Add the request header `Canary: true` only for the application host, including SignalR, and reload. Remove it and reload to return to the active release. Without a candidate, marked requests reach the active release and a banner says so. Use a separate browser profile because both versions share an origin.

The API chart must be configured with a separate Canary Secret. Canary shares the production database. Keep the production signing key and the production worker out of this slot.
