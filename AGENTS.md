# AGENTS.md

Repository-specific instructions and architectural decisions for `teams-genesys-bridge`. These rules complement (and take precedence over) global user instructions within this repository.

## Project Goal
Stateless bridge service in **.NET** between **Microsoft Teams** and **Genesys Cloud**, designed to run on **AKS (Azure Kubernetes Service)** with strict per-client isolation (one deployment/release per client).

## Closed Architectural Decisions

1. **.NET Stack and Native Container Image**
   - Develop entirely in **.NET 10 LTS** (`net10.0`, pinned in `global.json`).
   - Build container images natively with the .NET SDK (`dotnet publish /t:PublishContainer` and `Container*` MSBuild properties in `.csproj`/CLI). **Do not create a manual `Dockerfile`** unless there is a justified technical blocker.
   - Primary target: **AKS on Linux**. Enforce non-root user, lightweight base image (chiseled where applicable), immutable image tags (never `:latest`), health endpoints (`/health/live`, `/health/ready`), and graceful shutdown.

2. **Per-Client Isolation in AKS**
   - One stateless deployment/pod per client in AKS, with an explicit isolation boundary in code (`AllowedTenantId` + `IntegrationId` per instance).
   - One Genesys OAuth credential per instance, with least-privilege permissions and restricted to the cluster's static outbound public IP (NAT Gateway / egress).
   - Because Genesys cannot scope a credential to a single integration, cross-client isolation is enforced by the service itself.

3. **Microsoft Teams and Entra ID**
   - Use **Teams SDK for .NET** (reviewed reference: `2.3.0`; confirm latest compatible stable version before pinning).
   - **Discarded:** custom protocol implementation (11 packages) and Microsoft 365 Agents SDK.
   - Bot identity in our Entra ID (one per client), using **User-Assigned Managed Identity (UAMI)** or **Single-Tenant App Registration** (Microsoft deprecated new multi-tenant Azure Bot creation on 2025-07-31; Bot Framework Service still mediates cross-tenant Teams messaging so the client only uploads the `.zip` app package). Plan B if cross-tenant validation fails: register the bot in the client's tenant.

4. **Genesys Cloud**
   - Direct **REST API integration using `HttpClient`** (`PureCloudPlatform.Client.V2` discarded).
   - Implement OAuth (`client_credentials`) token acquisition and in-memory caching, inbound message sending, and outbound webhook signature validation when using Open Messaging.

5. **Stateless Correlation**
   - Correlate conversations using the recipient ID to avoid databases and distributed caches, preventing cross-user response leaks.

6. **Security and Configuration**
   - Secretless authentication from AKS via Workload Identity / federated credentials wherever applicable.
   - Zero plaintext secrets in the repository or `appsettings.json`; externalize all sensitive configuration for AKS.

## Repository Conventions
- **Language:**
  - All repository documentation (`README.md`, `ARCHITECTURE.md`, `AGENTS.md`, etc.) must be written in **English**.
  - Code, identifiers, and code comments must be in **English**.
  - Write code comments **only** when the code is not self-explanatory (explain *why*, not *what*).
- **KISS and YAGNI:** avoid unnecessary layers, abstractions, or dependencies.
- **Git & Branching:**
  - Two long-lived branches: `dev` (active development) and `main` (protected production branch).
  - Never commit or push directly to `main`; commit work to `dev` (or feature branches merged into `dev`) and promote `dev` -> `main` via Pull Request gated by CI (`Build, Audit & Test (.NET 10)` and `Validate Helm Chart & Raw Manifests`).
  - Use Conventional Commits (`feat:`, `fix:`, `refactor:`, `docs:`, `test:`, `chore:`), small focused commits.
- **Pending Feasibility Validations (before production code):**
  1. Cross-tenant setup (round-trip messaging between two tenants).
  2. Real inbound token inspection (`iss`, `aud`, `tenantId`).
  3. Concurrency test with two simultaneous users in Genesys and verification of whether the legacy endpoint is still active.
  4. Integrity of a long recipient ID returned by Genesys for stateless correlation.
  5. Secretless authentication from AKS (Workload Identity with UAMI or Single-Tenant App Registration).
  6. Real Genesys Open Messaging outbound webhook inspection to confirm `channel.id` carries the expected `IntegrationId`.
