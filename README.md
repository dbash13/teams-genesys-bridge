# teams-genesys-bridge

Stateless **.NET 10 LTS** bridge service between **Microsoft Teams** and **Genesys Cloud**, designed for **AKS (Azure Kubernetes Service)** with strict per-client isolation (one deployment/release per client).

## Highlights

- **.NET 10 LTS & Native Containers:** built on `net10.0` and packaged via native .NET SDK container publishing (`dotnet publish /t:PublishContainer`, no `Dockerfile`), targeting `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled` (chiseled, non-root `app` UID `1654`, with optional `@sha256:` digest pinning documented in `TeamsGenesysBridge.csproj`) and publishing immutable tags.
- **Per-Client Isolation:** one stateless release per client in AKS enforcing `AllowedTenantId`, `Genesys:IntegrationId`, and `personal` (1:1) Teams conversation scope in code, backed by a dedicated least-privilege Genesys OAuth client restricted to the cluster's static NAT Gateway egress IP.
- **Hardened Security:**
  - Microsoft-maintained JWT validation via **Teams SDK for .NET** (`Microsoft.Teams.Apps` `2.3.0`) with fail-closed startup validation (`AllowedHosts`, `AzureAd:ClientId`, `AzureAd:TenantId`, and `AzureAd:ClientCredentials`).
  - Strict listener isolation: public traffic (`/api/messages`, `/api/genesys/webhook`) on port `8080` with `AllowedHosts` filtering; operational endpoints (`/health/live`, `/health/ready`, `/metrics`) isolated on internal management port `8081` (never exposed on the Kubernetes `Service`).
  - Constant-time HMAC-SHA256 validation (`X-Hub-Signature-256`) and configurable timestamp anti-replay (`WebhookReplayWindowSeconds`, `RequireWebhookTimestamp`) on Genesys outbound webhooks.
  - HKDF/HMAC-signed stateless `RecipientId` bound to `(AllowedTenantId, IntegrationId)`, strict `ServiceUrl` host allowlisting, and disabled HTTP redirects (`AllowAutoRedirect = false`) with per-attempt request timeouts.
  - Secretless Entra ID authentication in AKS via Workload Identity (`SignedAssertionFilePath`) and externalized Genesys secrets (Azure Key Vault).
  - Supply-chain security: Central Package Management (`Directory.Packages.props`) with `NuGetAuditMode=all` (`low`+) and `TreatWarningsAsErrors=true`, SHA-pinned GitHub Actions, digest-pinned `cloudflare/cloudflared` connector image (`@sha256:`), Trivy `CRITICAL,HIGH` CVE gating, `origin/main` release ancestry enforcement, build provenance attestations, and keyless Cosign signatures by immutable `@sha256:` digest.
- **Flexible AKS Exposure:** Helm chart defaults to **Cloudflare Tunnel** (`exposure.mode: "cloudflare"`, internal `ClusterIP` only, fail-closed `NetworkPolicy` with private/CGNAT `:443` egress exclusions, and loopback-only `cloudflared` diagnostics) and can switch to TLS-enforced Kubernetes **Ingress** (`exposure.mode: "ingress"` with optional IP allowlisting and Cloudflare mTLS origin pulls).

See [ARCHITECTURE.md](./ARCHITECTURE.md) for flow diagrams and security details, and [AGENTS.md](./AGENTS.md) for repository conventions.

## Repository Structure

```text
teams-genesys-bridge/
├── src/
│   └── TeamsGenesysBridge/          # Stateless ASP.NET Core bridge service
├── tests/
│   └── TeamsGenesysBridge.Tests/    # xUnit v3 unit and integration test suite
├── deploy/
│   ├── helm/teams-genesys-bridge/   # Reusable AKS Helm chart (Cloudflare or Ingress)
│   ├── k8s/                         # Raw kubectl manifest example (without Helm)
│   └── clients/                     # Non-secret per-client Helm values examples
├── docs/
│   ├── deploy-helm.md               # Helm deployment guide (AKS Workload Identity, bare-metal cert, k3s secret)
│   └── deploy-without-helm.md       # Step-by-step deployment without Helm (kubectl / Docker)
├── teams-app/
│   └── template/                    # Parameterized Teams app manifest template
├── Directory.Build.props            # Shared analyzers, warnings-as-errors, NuGetAudit
├── Directory.Packages.props         # Central Package Management
├── global.json                      # Pinned .NET 10 LTS SDK + Microsoft.Testing.Platform
├── ARCHITECTURE.md
└── AGENTS.md
```

## Build, Audit, and Test

```bash
dotnet restore TeamsGenesysBridge.slnx
dotnet list TeamsGenesysBridge.slnx package --vulnerable --include-transitive
dotnet test -c Release --solution TeamsGenesysBridge.slnx
```

## Required Configuration

Never place secrets in `appsettings.json` or commit `.env` files. In AKS, configuration is supplied through environment variables and externalized Kubernetes Secrets (see [deploy/helm/teams-genesys-bridge/values.yaml](./deploy/helm/teams-genesys-bridge/values.yaml)):

| Key | Description |
|---|---|
| `ASPNETCORE_HTTP_PORTS` | Set to `8080;8081` so public (`8080`) and management (`8081`) listeners bind cleanly. |
| `AllowedHosts` | Semicolon-separated public hostnames (for example `acme-bridge.example.com`). Wildcard `*` is rejected outside `Development`. |
| `AzureAd__ClientId` | Bot UAMI or Single-Tenant App Registration Client ID (GUID). |
| `AzureAd__TenantId` | Home Entra ID Tenant ID owning the Bot UAMI or App Registration (required GUID). |
| `AzureAd__ClientCredentials__0__SourceType` | Set to `SignedAssertionFilePath` in AKS for Workload Identity (`Path` for certificates, `ClientSecret` for secret testing). |
| `Bridge__PublicPort` / `Bridge__ManagementPort` | Defaults to `8080` (API routes only) and `8081` (`/health/*` and `/metrics` only). |
| `Bridge__AllowedTenantId` | Client's Microsoft Teams Tenant ID (GUID). |
| `Bridge__KnownProxies` / `Bridge__KnownIPNetworks` | Trusted proxy IPs or CIDR ranges (e.g. `10.244.0.0/16`) required when `Bridge__TrustForwardedHeaders=true`. |
| `Bridge__Genesys__ApiBaseUrl` | Regional Genesys API HTTPS URL (e.g. `https://api.mypurecloud.ie`). |
| `Bridge__Genesys__LoginBaseUrl` | Regional Genesys OAuth HTTPS URL (e.g. `https://login.mypurecloud.ie`). |
| `Bridge__Genesys__IntegrationId` | Genesys Open Messaging Integration ID for this client. |
| `Bridge__Genesys__ClientId` | Genesys OAuth Client ID (from Key Vault Secret). |
| `Bridge__Genesys__ClientSecret` | Genesys OAuth Client Secret (from Key Vault Secret). |
| `Bridge__Genesys__WebhookSecret` | Outbound webhook HMAC secret, >= 16 chars (from Key Vault Secret). Rotate periodically (e.g. every 90 days) in sync with Genesys Cloud. |
| `Bridge__Genesys__WebhookReplayWindowSeconds` | Allowed webhook `channel.time` skew in seconds (`1..3600`, default `300`). |
| `Bridge__Genesys__RequireWebhookTimestamp` | Require `channel.time` on outbound webhooks (`false` by default until verified against real Genesys payloads). |
| `Bridge__CorrelationSecret` | Recommended dedicated correlation signing key (>= 16 chars) to decouple rotation from `WebhookSecret`; derived via HKDF from `WebhookSecret` when omitted. |
| `Bridge__PreviousCorrelationSecret` | Optional previous correlation key (>= 16 chars) accepted alongside `CorrelationSecret` to deliver in-flight replies during zero-downtime key rotation. |

### Secret Rotation Guidance

- **`WebhookSecret` (and `Genesys:ClientSecret`):** Rotate on a regular cadence (for example every 90 days) during a coordinated update with Genesys Cloud Open Messaging / OAuth configuration.
- **`CorrelationSecret`:** Because `RecipientId` is also `channel.from.id` in Genesys, changing `CorrelationSecret` alters `from.id` for subsequent inbound messages (starting a new Genesys conversation). Perform rotation during a low-traffic maintenance window by keeping the outgoing key in `Bridge__PreviousCorrelationSecret` and setting the new key in `Bridge__CorrelationSecret` until in-flight conversations drain, then remove `Bridge__PreviousCorrelationSecret`.

## Container Publishing & AKS Deployment

Publish an immutable container image natively with the .NET 10 SDK:

```bash
dotnet publish src/TeamsGenesysBridge/TeamsGenesysBridge.csproj \
  -c Release \
  -r linux-x64 \
  /t:PublishContainer \
  -p:ContainerRegistry=<your-acr>.azurecr.io \
  -p:ContainerRepository=teams-genesys-bridge \
  -p:ContainerImageTag=<semver>-<git-sha>
```

Deploy an isolated release per client with Helm (from the published GHCR OCI chart or a local clone; defaults to `exposure.mode=cloudflare`, set `--set exposure.mode=ingress` for TLS-enabled Kubernetes Ingress):

```bash
helm upgrade --install bridge-<client> oci://ghcr.io/dbash13/charts/teams-genesys-bridge \
  --version <semver> \
  -n bridge-<client> --create-namespace \
  -f ./deploy/clients/<client>.values.yaml \
  --set image.tag=<semver>
```

Pushing a SemVer tag (for example `v0.1.0`) from a commit that is an ancestor of `origin/main` triggers [.github/workflows/release.yml](./.github/workflows/release.yml) inside the protected `production` GitHub environment. The pipeline runs the full .NET audit/test suite, scans both the built bridge image and the pinned `cloudflared` image with Trivy (`CRITICAL,HIGH`), publishes the native .NET container image and OCI Helm chart to GHCR, generates GitHub build provenance attestations, and signs both OCI artifacts keyless with Cosign.

When exposing via **Cloudflare Tunnel**, route only `/api/messages` and `/api/genesys/webhook` (never `/health/*` or `/metrics`) and bypass *Bot Fight Mode* / *Managed Challenge* for those two API paths in Cloudflare WAF.

For full Helm deployment guides covering **AKS Workload Identity**, **bare-metal / k3s certificate authentication**, and **k3s client-secret testing**, see [docs/deploy-helm.md](./docs/deploy-helm.md).

For deploying without Helm (plain `kubectl apply` on AKS/k3s or a standalone hardened Docker/Podman container), see [docs/deploy-without-helm.md](./docs/deploy-without-helm.md).

## License

This project is licensed under the **PolyForm Noncommercial License 1.0.0** (`PolyForm-Noncommercial-1.0.0`). See [LICENSE](./LICENSE) and [NOTICE](./NOTICE) for full terms.

- **Attribution required:** any redistribution must preserve the license text/URL and the `Required Notice:` line in [NOTICE](./NOTICE).
- **Noncommercial only:** commercial use is prohibited except under a separate commercial license or written authorization granted by the copyright holder.
