# Architecture of `teams-genesys-bridge`

Architectural reference for the stateless bridge service between **Microsoft Teams** and **Genesys Cloud**, deployed on **AKS (Azure Kubernetes Service)** with strict per-client isolation.

## 1. Overview and Principles

- **Stateless:** no database or distributed cache. All information required to route replies back to Teams is carried in a cryptographically authenticated recipient correlation ID. Because there is no shared state across replicas, webhook delivery is intentionally **at-least-once** (if Genesys retries after a network timeout, a user may rarely receive a duplicate message; permanent Teams `4xx` errors such as blocked bots are acknowledged with `200 OK` to stop retries).
- **Per-client isolation (one instance per client):** each client gets its own AKS deployment/release, its own Entra ID App Registration, and its own Genesys Cloud OAuth credential.
- **KISS and YAGNI:** minimal **.NET 10 LTS** service design without heavy SDKs or unnecessary abstraction layers.
- **Defense-in-depth security:** Microsoft-maintained JWT validation (Teams SDK) with fail-closed startup enforcement, strict listener separation (`8080` public API vs `8081` internal management), `AllowedHosts` filtering, HMAC-SHA256 + timestamp anti-replay webhook verification, HKDF-bound signed correlation IDs, strict `ServiceUrl` host allowlisting (anti-SSRF), fixed egress IP (NAT Gateway), and secretless Entra ID authentication (Workload Identity).

## 2. Component and Flow Diagram

```mermaid
flowchart LR
    subgraph ClientTenant["Client Teams Tenant"]
        U["Teams User (1:1 personal)"]
    end

    subgraph Microsoft["Microsoft / Entra ID"]
        BF["Bot Framework / Teams Channel"]
        EID["Entra ID (UAMI or Single-Tenant Bot Identity per client)"]
    end

    subgraph Edge["Public Edge (Configurable)"]
        CF["Cloudflare Tunnel (default) or AKS TLS Ingress"]
    end

    subgraph AKS["AKS (Namespace / Release per client)"]
        SVC["ClusterIP Service (:8080 only)"]
        POD["teams-genesys-bridge (.NET 10 stateless: :8080 API, :8081 health/metrics)"]
        PROM["Prometheus / Kubelet Probes (:8081 internal only)"]
        NAT["Azure NAT Gateway (Static Public IP)"]
        KV["Azure Key Vault (Externalized Secrets)"]
    end

    subgraph Genesys["Genesys Cloud"]
        GAPI["REST API (OAuth + Open Messaging)"]
        GWH["Outbound Webhook (HMAC)"]
    end

    U <--> BF
    BF -- "POST /api/messages (JWT)" --> CF
    GWH -- "POST /api/genesys/webhook (HMAC)" --> CF
    CF -- "HTTP internal (only /api/*)" --> SVC
    SVC -- ":8080" --> POD
    PROM -. ":8081" .-> POD
    POD -- "Workload Identity / FIC" --> EID
    POD -- "POST inbound message" --> NAT
    NAT --> GAPI
    POD -- "Proactive reply (allowlisted ServiceUrl)" --> BF
    KV -. "Genesys Secrets" .-> POD
```

### Inbound Flow (Teams -> Genesys)
1. A user sends a message in a Teams 1:1 chat; Bot Framework calls `POST /api/messages` on public port `8080` with a signed JWT and a validated `Host` header (`AllowedHosts`).
2. **Teams SDK for .NET** (`2.3.0`) validates the token signature, issuer, audience, and `serviceurl` claim.
3. `TenantIsolationGuard` verifies that `activity.TenantId` and `activity.Conversation.TenantId` do not disagree and match the instance's configured `AllowedTenantId`.
4. `TeamsInboundHandler` enforces `personal` conversation scope: messages with `isGroup == true` or a non-`personal` `conversationType` (`groupChat`, `channel`) are silently dropped and recorded via `bridge.inbound.rejected` (`reason="unsupported_conversation_scope"`).
5. `ServiceUrlValidator` verifies that `ServiceUrl` is a strict `https://` endpoint under an allowlisted Microsoft domain (`smba.trafficmanager.net`, `.botframework.com`, `.teams.microsoft.com`), preventing SSRF and bot token exfiltration.
6. `RecipientIdCodec` builds a compact, authenticated correlation ID (`v1.<payloadBase64Url>.<hmac128Base64Url>`) signed with a per-client key derived via `HKDF-SHA256` bound to `(AllowedTenantId, IntegrationId)`.
7. `GenesysClient` acquires an OAuth token (`client_credentials`, cached in memory with early-revocation `401` recovery and bounded transient retry on `429`/`502`/`503`/`504`/per-attempt timeouts) using `SocketsHttpHandler` with `AllowAutoRedirect = false` and posts the inbound message to Genesys REST API via the cluster's static NAT Gateway IP.

### Outbound Flow (Genesys -> Teams)
1. Genesys sends the agent/flow reply to `POST /api/genesys/webhook` on public port `8080`.
2. The endpoint enforces `application/json` (`415`) and payload size bounds (`413`), then validates `X-Hub-Signature-256` in constant time (`CryptographicOperations.FixedTimeEquals`).
3. `TenantIsolationGuard` verifies that `channel.id` matches the configured `IntegrationId`.
4. Anti-replay timestamp validation inspects `channel.time` against `WebhookReplayWindowSeconds` (default `300` seconds): malformed timestamps return `400 Bad Request`, timestamps outside `+-window` return `401 Unauthorized`, and missing timestamps return `400 Bad Request` when `RequireWebhookTimestamp` is `true` (default `false` until verified against real Genesys payloads).
5. `RecipientIdCodec` verifies the 128-bit HMAC tag in constant time (using `CorrelationSecret` and optional `PreviousCorrelationSecret` during rotation), expands the target, and re-validates `ServiceUrl` against `ServiceUrlValidator` before decoding.
6. `TeamsProactiveSender` sends the reply back to Teams via Teams SDK using Workload Identity (`SignedAssertionFilePath` reading `AZURE_FEDERATED_TOKEN_FILE`).

## 3. Closed Architectural Decisions

| Area | Chosen Approach | Discarded Alternatives | Rationale |
|---|---|---|---|
| **Runtime & Stack** | **.NET 10 LTS** (`net10.0`) | Non-LTS / STS runtimes | Long-term support, strong AKS performance, and native container publishing. |
| **Containerization** | Native .NET SDK image (`dotnet publish /t:PublishContainer`, `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled` with optional `@sha256:` pinning documented in `TeamsGenesysBridge.csproj`) | Manual `Dockerfile` | Lower maintenance, minimal attack surface, and non-root (`app`, UID `1654`) by default. |
| **Microsoft Teams Side** | **Teams SDK for .NET** (`Microsoft.Teams.Apps` `2.3.0`) | Custom protocol (11 packages) and Microsoft 365 Agents SDK | Microsoft-maintained JWT validation without mandatory state storage or heavy Azure dependencies. |
| **Bot Registration** | UAMI or Single-Tenant App Registration in our Entra ID (one per client) | Legacy multi-tenant Azure Bot (deprecated 2025-07-31); client-tenant registration kept as Plan B | Bot Framework mediates cross-tenant Teams delivery; client only uploads the `.zip` app package while we keep secretless AKS Workload Identity governance. |
| **Genesys Cloud Side** | Direct REST API with `HttpClient` (`AllowAutoRedirect = false`, per-attempt timeouts) + thread-safe OAuth cache + transient retry | `PureCloudPlatform.Client.V2` | Avoids bloated SDK dependencies while handling `401` eviction and `429`/`5xx`/timeout retries cleanly. |
| **Correlation** | HKDF/HMAC-signed stateless recipient ID | Database or distributed cache | Eliminates shared state, prevents tampering/SSRF, and blocks cross-client replay. |
| **AKS Exposure & Isolation** | Public API on `:8080` (`ClusterIP` Service) + internal management on `:8081`; Helm defaults to **Cloudflare Tunnel** (`cloudflare`) with switchable TLS **Kubernetes Ingress** (`ingress`) | Single-port exposure or coupling application code to a tunnel | Prevents accidental exposure of `/metrics` and `/health/*` while supporting Cloudflare Tunnel or TLS Ingress cleanly. |

## 4. Security Hardening Controls

- **Fail-closed startup (`BridgeOptionsValidator`):** refuses to start if `AllowedTenantId`, `AzureAd:ClientId`, or `AzureAd:TenantId` is missing/invalid, if `AzureAd:ClientCredentials` is missing/invalid outside `Development`, if `AllowedHosts` is empty or contains `"*"` outside `Development`, if `PublicPort == ManagementPort`, if `AzureAd:DangerouslyAllowUnauthenticatedRequests` is enabled outside `Development`, if `TrustForwardedHeaders=true` lacks valid `KnownProxies` or `KnownIPNetworks` CIDRs, if Genesys URLs are not strict `https://`, or if `WebhookSecret` / `CorrelationSecret` has insufficient length.
- **Listener & Route Isolation (`Program.cs`):** Kestrel listens on both `Bridge:PublicPort` (`8080`) and `Bridge:ManagementPort` (`8081`). `HostFilteringMiddleware` (`AllowedHosts`) runs only on public-port requests so kubelet Pod-IP probes and Prometheus scrapers on `8081` succeed without relaxing public `Host` validation. Requests to `/metrics`, `/health/live`, and `/health/ready` return `404` on port `8080`, and `/api/*` routes return `404` on port `8081`.
- **Anti-SSRF, Redirect Hardening & Correlation Integrity:** `ServiceUrlValidator` blocks IP literals, `localhost`, non-default ports, credentials, query strings, and non-Microsoft domains; both Genesys `HttpClient`s disable HTTP auto-redirects (`AllowAutoRedirect = false`) and enforce per-attempt timeouts inside `GenesysTransientRetryHandler`; `RecipientIdCodec` signs every correlation token with an HKDF key bound to `(AllowedTenantId, IntegrationId)`.
- **Secret Rotation Guidance:** rotate `WebhookSecret` and Genesys `ClientSecret` periodically (for example every 90 days). Because the signed correlation ID is also `channel.from.id` in Genesys, rotating `CorrelationSecret` changes `from.id` for subsequent inbound messages (starting a new Genesys conversation); perform rotation during a low-traffic maintenance window by placing the outgoing key in `PreviousCorrelationSecret` and the new key in `CorrelationSecret` until in-flight conversations drain, then remove `PreviousCorrelationSecret`.
- **Kubernetes Network & Ingress Controls:** Helm `NetworkPolicy` fails closed unless `exposure.cloudflare.deployConnector=true` or non-empty ingress selectors are provided, separates `:8080` ingress (API traffic) from `:8081` ingress (metrics scraping), and restricts `:443` egress via `egress443ExceptCidrs` (blocking RFC1918, loopback, link-local IMDS `169.254.0.0/16`, and CGNAT `100.64.0.0/10`).
- **Observability & Graceful Drain:** structured `Information` logs record message IDs and sanitized conversation IDs in both directions (never user message text), paired with `System.Diagnostics.Metrics` counters (`TeamsGenesysBridge` meter). Pods use a native 5-second Kubernetes `preStop` sleep plus a 20-second `ShutdownTimeout` within `terminationGracePeriodSeconds: 30` and fail `/health/ready` immediately on `SIGTERM`.
- **DoS & Log-Forging Protection:** Kestrel `MaxRequestBodySize` defaults to 256 KB (`Server` header suppressed), `GenesysWebhookEndpoint` bounds stream reads without exception-driven flow, `LogSanitizer` strips control characters (`\r`, `\n`, `\t`), and non-Development environments emit structured JSON console logs.
- **Supply-Chain & Release Controls:** Central Package Management (`Directory.Packages.props`), `NuGetAuditMode=all` (`NuGetAuditLevel=low` + `TreatWarningsAsErrors=true`), 40-character SHA-pinned GitHub Actions, digest-pinned `cloudflare/cloudflared` image (`@sha256:` in Helm `values.yaml`; `ContainerBaseImage` uses `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled` with optional MCR `@sha256:` pinning documented in `TeamsGenesysBridge.csproj`), Trivy `CRITICAL,HIGH` CVE gating in CI and release, `environment: production` approval, `origin/main` ancestry enforcement on release tags, GitHub build provenance attestations (`actions/attest-build-provenance`), and keyless Cosign signatures on both container and Helm OCI artifacts by immutable `@sha256:` digest.

## 5. AKS Exposure Modes (Cloudflare Tunnel vs. Kubernetes Ingress)

The Helm chart (`deploy/helm/teams-genesys-bridge`) supports two exposure modes via `exposure.mode`:

1. **`cloudflare` (default):**
   - Service runs purely as an internal `ClusterIP` (`:8080` only) with zero public LoadBalancer IPs.
   - Supports either a shared/remotely-managed cluster `cloudflared` (`exposure.cloudflare.deployConnector: false`) or a dedicated per-client non-root `cloudflared` Deployment (`deployConnector: true`) hardened with a `PodDisruptionBudget`, `topologySpreadConstraints`, loopback-only metrics (`127.0.0.1:2000`, `--management-diagnostics=false`), and `cloudflared tunnel --metrics 127.0.0.1:2000 ready` exec probes.
   - **Operational rules when using Cloudflare:**
     - Route **only** `/api/messages` and `/api/genesys/webhook` in the tunnel; never expose `/health/live`, `/health/ready`, or `/metrics` publicly.
     - Create a Cloudflare WAF skip/bypass rule disabling *Bot Fight Mode* and *Managed Challenge* on `/api/messages` and `/api/genesys/webhook` so Microsoft Bot Framework and Genesys Cloud webhooks are never challenged.
2. **`ingress`:**
   - Enforces mandatory TLS (`exposure.ingress.tls.enabled=true` is verified fail-closed at render time) and exposes strictly `Exact` paths `/api/messages` and `/api/genesys/webhook`.
   - Supports origin protection via `exposure.ingress.whitelistSourceRange` (`nginx.ingress.kubernetes.io/whitelist-source-range`) and `exposure.ingress.authenticatedOriginPulls` (mTLS client verification using a Kubernetes CA secret).

## 6. Pending Feasibility Validations (Before Production Rollout)

| # | Validation | Goal | Plan B on Failure |
|---|---|---|---|
| 1 | Cross-tenant setup (round-trip) | Confirm inbound and outbound messaging with a UAMI or Single-Tenant bot registered in our Entra ID installed in the client tenant. | Register the bot as single-tenant in the client's Entra ID. |
| 2 | Real inbound token inspection | Verify actual claims (`iss`, `aud`, `tenantId`) issued for the client tenant. | Adjust `TenantId` extraction in `TenantIsolationGuard` after SDK JWT validation. |
| 3 | Genesys concurrency (2 users) | Rule out cross-user response leaks and check if the legacy endpoint is still alive. | Standardize exclusively on Open Messaging API. |
| 4 | Signed recipient ID length in Genesys | Verify Genesys returns `v1.<payload>.<mac128>` (~105 chars) intact in `channel.to.id`. | Shorten conversation prefix table or evaluate minimal TTL cache only if Genesys truncates. |
| 5 | Secretless auth from AKS | Confirm bot token acquisition via Workload Identity (`SignedAssertionFilePath`) with UAMI or Single-Tenant FIC. | Key Vault certificate with CSI Driver and automated rotation. |
| 6 | Real Genesys webhook `channel.id` & `channel.time` | Confirm with a real Open Messaging outbound webhook that `channel.id` contains `IntegrationId` and verify `channel.time` format before enabling `RequireWebhookTimestamp=true`. | Update `GenesysWebhookEndpoint` integration check to read the confirmed field from the real payload. |
