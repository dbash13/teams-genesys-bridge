# teams-genesys-bridge

Stateless **.NET 10 LTS** bridge service between **Microsoft Teams** and **Genesys Cloud**, designed for **AKS (Azure Kubernetes Service)** with strict per-client isolation (one deployment/release per client).

## Highlights

- **.NET 10 LTS & Native Containers:** built on `net10.0` and packaged via native .NET SDK container publishing (`dotnet publish /t:PublishContainer`, no `Dockerfile`), targeting `aspnet:10.0-noble-chiseled` as a non-root user (`app`, UID `1654`) with immutable tags.
- **Per-Client Isolation:** one stateless release per client in AKS enforcing `AllowedTenantId` and `Genesys:IntegrationId` in code, backed by a dedicated least-privilege Genesys OAuth client restricted to the cluster's static NAT Gateway egress IP.
- **Hardened Security:**
  - Microsoft-maintained JWT validation via **Teams SDK for .NET** (`Microsoft.Teams.Apps` `2.3.0`) with fail-closed startup checks.
  - Constant-time HMAC-SHA256 validation (`X-Hub-Signature-256`) on Genesys outbound webhooks.
  - HKDF/HMAC-signed stateless `RecipientId` bound to `(AllowedTenantId, IntegrationId)` + strict `ServiceUrl` allowlisting to prevent SSRF and cross-client token replay.
  - Secretless Entra ID authentication in AKS via Workload Identity (`SignedAssertionFilePath`) and externalized Genesys secrets (Azure Key Vault).
  - Central Package Management (`Directory.Packages.props`) with `NuGetAuditMode=all` (`low`+) and `TreatWarningsAsErrors=true`.
- **Flexible AKS Exposure:** Helm chart defaults to **Cloudflare Tunnel** (`exposure.mode: "cloudflare"`, internal `ClusterIP` only) and can switch to standard Kubernetes TLS **Ingress** (`exposure.mode: "ingress"`).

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
| `AzureAd__ClientId` | Bot UAMI or Single-Tenant App Registration Client ID (GUID). |
| `AzureAd__TenantId` | Home Entra ID Tenant ID owning the Bot UAMI or App Registration. |
| `AzureAd__ClientCredentials__0__SourceType` | Set to `SignedAssertionFilePath` in AKS for Workload Identity. |
| `Bridge__AllowedTenantId` | Client's Microsoft Teams Tenant ID (GUID). |
| `Bridge__Genesys__ApiBaseUrl` | Regional Genesys API HTTPS URL (e.g. `https://api.mypurecloud.ie`). |
| `Bridge__Genesys__LoginBaseUrl` | Regional Genesys OAuth HTTPS URL (e.g. `https://login.mypurecloud.ie`). |
| `Bridge__Genesys__IntegrationId` | Genesys Open Messaging Integration ID for this client. |
| `Bridge__Genesys__ClientId` | Genesys OAuth Client ID (from Key Vault Secret). |
| `Bridge__Genesys__ClientSecret` | Genesys OAuth Client Secret (from Key Vault Secret). |
| `Bridge__Genesys__WebhookSecret` | Outbound webhook HMAC secret, >= 16 chars (from Key Vault Secret). |
| `Bridge__CorrelationSecret` | Recommended dedicated correlation signing key (>= 16 chars) to decouple rotation from `WebhookSecret`; derived via HKDF from `WebhookSecret` when omitted. Rotate during a low-traffic window because changing it updates `channel.from.id` for new inbound messages. |
| `Bridge__PreviousCorrelationSecret` | Optional previous correlation key (>= 16 chars) accepted alongside `CorrelationSecret` to deliver in-flight replies during key rotation. |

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

Deploy an isolated release per client with Helm (from the published GHCR OCI chart or a local clone; defaults to `exposure.mode=cloudflare`, set `--set exposure.mode=ingress` for standard Kubernetes Ingress):

```bash
helm upgrade --install bridge-<client> oci://ghcr.io/dbash13/charts/teams-genesys-bridge \
  --version <semver> \
  -n bridge-<client> --create-namespace \
  -f ./deploy/clients/<client>.values.yaml \
  --set image.tag=<semver>
```

Pushing a SemVer tag (for example `v0.1.0`) triggers [.github/workflows/release.yml](./.github/workflows/release.yml) to verify all tests/audits and publish both the native .NET container image (`ghcr.io/dbash13/teams-genesys-bridge:<semver>`) and the OCI Helm chart (`oci://ghcr.io/dbash13/charts/teams-genesys-bridge`).

When exposing via **Cloudflare Tunnel**, route only `/api/messages` and `/api/genesys/webhook` (never `/health/*`) and bypass *Bot Fight Mode* / *Managed Challenge* for those two API paths in Cloudflare WAF.

For full Helm deployment guides covering **AKS Workload Identity**, **bare-metal / k3s certificate authentication**, and **k3s client-secret testing**, see [docs/deploy-helm.md](./docs/deploy-helm.md).

For deploying without Helm (plain `kubectl apply` on AKS/k3s or a standalone hardened Docker/Podman container), see [docs/deploy-without-helm.md](./docs/deploy-without-helm.md).

## License

This project is licensed under the **PolyForm Noncommercial License 1.0.0** (`PolyForm-Noncommercial-1.0.0`). See [LICENSE](./LICENSE) and [NOTICE](./NOTICE) for full terms.

- **Attribution required:** any redistribution must preserve the license text/URL and the `Required Notice:` line in [NOTICE](./NOTICE).
- **Noncommercial only:** commercial use is prohibited except under a separate commercial license or written authorization granted by the copyright holder.
