# Architecture of `teams-genesys-bridge`

Architectural reference for the stateless bridge service between **Microsoft Teams** and **Genesys Cloud**, deployed on **AKS (Azure Kubernetes Service)** with strict per-client isolation.

## 1. Overview and Principles

- **Stateless:** no database or distributed cache. All information required to route replies back to Teams is carried in a cryptographically authenticated recipient correlation ID. Because there is no shared state across replicas, webhook delivery is intentionally **at-least-once** (if Genesys retries after a network timeout, a user may rarely receive a duplicate message; permanent Teams `4xx` errors such as blocked bots are acknowledged with `200 OK` to stop retries).
- **Per-client isolation (one instance per client):** each client gets its own AKS deployment/release, its own Entra ID App Registration, and its own Genesys Cloud OAuth credential.
- **KISS and YAGNI:** minimal **.NET 10 LTS** service design without heavy SDKs or unnecessary abstraction layers.
- **Defense-in-depth security:** Microsoft-maintained JWT validation (Teams SDK) with fail-closed startup enforcement, HMAC-SHA256 webhook verification, HKDF-bound signed correlation IDs, strict `ServiceUrl` host allowlisting (anti-SSRF), fixed egress IP (NAT Gateway), and secretless Entra ID authentication (Workload Identity).

## 2. Component and Flow Diagram

```mermaid
flowchart LR
    subgraph ClientTenant["Client Teams Tenant"]
        U["Teams User"]
    end

    subgraph Microsoft["Microsoft / Entra ID"]
        BF["Bot Framework / Teams Channel"]
        EID["Entra ID (UAMI or Single-Tenant Bot Identity per client)"]
    end

    subgraph Edge["Public Edge (Configurable)"]
        CF["Cloudflare Tunnel (default) or AKS TLS Ingress"]
    end

    subgraph AKS["AKS (Namespace / Release per client)"]
        SVC["ClusterIP Service (:8080)"]
        POD["teams-genesys-bridge (.NET 10 stateless)"]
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
    SVC --> POD
    POD -- "Workload Identity / FIC" --> EID
    POD -- "POST inbound message" --> NAT
    NAT --> GAPI
    POD -- "Proactive reply (allowlisted ServiceUrl)" --> BF
    KV -. "Genesys Secrets" .-> POD
```

### Inbound Flow (Teams -> Genesys)
1. A user sends a message in Teams; Bot Framework calls `POST /api/messages` with a signed JWT.
2. **Teams SDK for .NET** (`2.3.0`) validates the token signature, issuer, audience, and `serviceurl` claim.
3. `TenantIsolationGuard` verifies that `activity.TenantId` and `activity.Conversation.TenantId` do not disagree and match the instance's configured `AllowedTenantId`.
4. `ServiceUrlValidator` verifies that `ServiceUrl` is a strict `https://` endpoint under an allowlisted Microsoft domain (`smba.trafficmanager.net`, `.botframework.com`, `.teams.microsoft.com`), preventing SSRF and bot token exfiltration.
5. `RecipientIdCodec` builds a compact, authenticated correlation ID (`v1.<payloadBase64Url>.<hmac128Base64Url>`) signed with a per-client key derived via `HKDF-SHA256` bound to `(AllowedTenantId, IntegrationId)`.
6. `GenesysClient` acquires an OAuth token (`client_credentials`, cached in memory with early-revocation `401` recovery and bounded transient retry on `429`/`502`/`503`/`504`) and posts the inbound message to Genesys REST API via the cluster's static NAT Gateway IP.

### Outbound Flow (Genesys -> Teams)
1. Genesys sends the agent/flow reply to `POST /api/genesys/webhook`.
2. The endpoint enforces `application/json` (`415`) and payload size bounds (`413`), then validates `X-Hub-Signature-256` in constant time (`CryptographicOperations.FixedTimeEquals`).
3. `TenantIsolationGuard` verifies that `channel.id` matches the configured `IntegrationId`.
4. `RecipientIdCodec` verifies the 128-bit HMAC tag in constant time, expands the target, and re-validates `ServiceUrl` against `ServiceUrlValidator` before decoding.
5. `TeamsProactiveSender` sends the reply back to Teams via Teams SDK using Workload Identity (`SignedAssertionFilePath` reading `AZURE_FEDERATED_TOKEN_FILE`).

## 3. Closed Architectural Decisions

| Area | Chosen Approach | Discarded Alternatives | Rationale |
|---|---|---|---|
| **Runtime & Stack** | **.NET 10 LTS** (`net10.0`) | Non-LTS / STS runtimes | Long-term support, strong AKS performance, and native container publishing. |
| **Containerization** | Native .NET SDK image (`dotnet publish /t:PublishContainer`, `aspnet:10.0-noble-chiseled`) | Manual `Dockerfile` | Lower maintenance, minimal attack surface, and non-root (`app`, UID `1654`) by default. |
| **Microsoft Teams Side** | **Teams SDK for .NET** (`Microsoft.Teams.Apps` `2.3.0`) | Custom protocol (11 packages) and Microsoft 365 Agents SDK | Microsoft-maintained JWT validation without mandatory state storage or heavy Azure dependencies. |
| **Bot Registration** | UAMI or Single-Tenant App Registration in our Entra ID (one per client) | Legacy multi-tenant Azure Bot (deprecated 2025-07-31); client-tenant registration kept as Plan B | Bot Framework mediates cross-tenant Teams delivery; client only uploads the `.zip` app package while we keep secretless AKS Workload Identity governance. |
| **Genesys Cloud Side** | Direct REST API with `HttpClient` + thread-safe OAuth cache + transient retry | `PureCloudPlatform.Client.V2` | Avoids bloated SDK dependencies while handling `401` eviction and `429`/`5xx` retries cleanly. |
| **Correlation** | HKDF/HMAC-signed stateless recipient ID | Database or distributed cache | Eliminates shared state, prevents tampering/SSRF, and blocks cross-client replay. |
| **AKS Exposure** | Transport-agnostic HTTP `:8080`; Helm defaults to **Cloudflare Tunnel** (`cloudflare`) with switchable **Kubernetes Ingress** (`ingress`) | Coupling application code to a specific tunnel/proxy | Works seamlessly behind Cloudflare Tunnel (`ClusterIP` only) or standard TLS Ingress. |

## 4. Security Hardening Controls

- **Fail-closed startup (`BridgeOptionsValidator`):** refuses to start if `AllowedTenantId` or `AzureAd:ClientId` is missing/invalid, if `AzureAd:DangerouslyAllowUnauthenticatedRequests` is enabled outside `Development`, if Genesys URLs are not strict `https://`, or if `WebhookSecret` has insufficient length.
- **Anti-SSRF & Correlation Integrity:** `ServiceUrlValidator` blocks IP literals, `localhost`, non-default ports, credentials, query strings, and non-Microsoft domains; `RecipientIdCodec` signs every correlation token with an HKDF key bound to `(AllowedTenantId, IntegrationId)`. Note on rotation: because the signed correlation ID is also `channel.from.id` in Genesys, rotating `CorrelationSecret` changes `from.id` for subsequent inbound messages (starting a new Genesys conversation), while `PreviousCorrelationSecret` ensures in-flight replies still route back cleanly; schedule `CorrelationSecret` rotation during a maintenance window with no active conversations.
- **Observability & Graceful Drain:** structured `Information` logs record message IDs and sanitized conversation IDs in both directions (never user message text), paired with `System.Diagnostics.Metrics` counters (`TeamsGenesysBridge` meter). Pods use a native 5-second Kubernetes `preStop` sleep plus a 20-second `ShutdownTimeout` within `terminationGracePeriodSeconds: 30` and fail `/health/ready` immediately on `SIGTERM`.
- **DoS & Log-Forging Protection:** Kestrel `MaxRequestBodySize` defaults to 256 KB (`Server` header suppressed), `GenesysWebhookEndpoint` bounds stream reads without exception-driven flow, `LogSanitizer` strips control characters (`\r`, `\n`, `\t`), and non-Development environments emit structured JSON console logs.
- **Supply-Chain Hygiene:** Central Package Management (`Directory.Packages.props`) and `NuGetAuditMode=all` (`NuGetAuditLevel=low` + `TreatWarningsAsErrors=true`) fail builds on any direct or transitive vulnerability.

## 5. AKS Exposure Modes (Cloudflare Tunnel vs. Kubernetes Ingress)

The Helm chart (`deploy/helm/teams-genesys-bridge`) supports two exposure modes via `exposure.mode`:

1. **`cloudflare` (default):**
   - Service runs purely as an internal `ClusterIP` (`:8080`) with zero public LoadBalancer IPs.
   - Supports either a shared/remotely-managed cluster `cloudflared` (`exposure.cloudflare.deployConnector: false`) or a dedicated per-client non-root `cloudflared` Deployment (`deployConnector: true`).
   - **Operational rules when using Cloudflare:**
     - Route **only** `/api/messages` and `/api/genesys/webhook` in the tunnel; never expose `/health/live` or `/health/ready` publicly.
     - Create a Cloudflare WAF skip/bypass rule disabling *Bot Fight Mode* and *Managed Challenge* on `/api/messages` and `/api/genesys/webhook` so Microsoft Bot Framework and Genesys Cloud webhooks are never challenged.
2. **`ingress`:**
   - Renders a standard `networking.k8s.io/v1` TLS `Ingress` exposing strictly `Exact` paths `/api/messages` and `/api/genesys/webhook`.

## 6. Pending Feasibility Validations (Before Production Rollout)

| # | Validation | Goal | Plan B on Failure |
|---|---|---|---|
| 1 | Cross-tenant setup (round-trip) | Confirm inbound and outbound messaging with a UAMI or Single-Tenant bot registered in our Entra ID installed in the client tenant. | Register the bot as single-tenant in the client's Entra ID. |
| 2 | Real inbound token inspection | Verify actual claims (`iss`, `aud`, `tenantId`) issued for the client tenant. | Adjust `TenantId` extraction in `TenantIsolationGuard` after SDK JWT validation. |
| 3 | Genesys concurrency (2 users) | Rule out cross-user response leaks and check if the legacy endpoint is still alive. | Standardize exclusively on Open Messaging API. |
| 4 | Signed recipient ID length in Genesys | Verify Genesys returns `v1.<payload>.<mac128>` (~105 chars) intact in `channel.to.id`. | Shorten conversation prefix table or evaluate minimal TTL cache only if Genesys truncates. |
| 5 | Secretless auth from AKS | Confirm bot token acquisition via Workload Identity (`SignedAssertionFilePath`) with UAMI or Single-Tenant FIC. | Key Vault certificate with CSI Driver and automated rotation. |
| 6 | Real Genesys webhook `channel.id` | Confirm with a real Open Messaging outbound webhook that `channel.id` contains `IntegrationId`. | Update `GenesysWebhookEndpoint` integration check to read the confirmed field from the real payload. |
