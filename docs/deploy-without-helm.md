# Deploying Without Helm

This guide covers how to publish the native container image and deploy `teams-genesys-bridge` without Helm, either directly to **AKS with `kubectl`** or as a **standalone container** (`docker` / `podman`) behind Cloudflare Tunnel or a reverse proxy.

---

## 1. Use the Published Image (or Build Your Own)

Prebuilt immutable Linux chiseled images are published to GHCR on every release tag from `main`, scanned with Trivy (`CRITICAL,HIGH`), attested with GitHub build provenance, and signed keyless with Cosign:

```text
ghcr.io/dbash13/teams-genesys-bridge:0.1.4
```

*(Prefer pinning by `@sha256:<digest>` in production manifests so the exact verified image cannot drift.)*

If you prefer to build and push to your own private registry (such as Azure Container Registry), no `Dockerfile` is needed:

```bash
dotnet publish src/TeamsGenesysBridge/TeamsGenesysBridge.csproj \
  -c Release \
  -r linux-x64 \
  /t:PublishContainer \
  -p:ContainerRegistry=<your-acr>.azurecr.io \
  -p:ContainerRepository=teams-genesys-bridge \
  -p:ContainerImageTag=0.1.0-<git-sha>
```

To load the image into a local Docker/Podman daemon instead of pushing to a remote registry, omit `-p:ContainerRegistry` and specify `-p:ContainerImageTag=0.1.0-local`.

---

## 2. Deploy to AKS with Plain `kubectl` (No Helm)

A complete, hardened per-client manifest is provided in [deploy/k8s/bridge-client.example.yaml](../deploy/k8s/bridge-client.example.yaml). It enforces:
- Dual listener separation: public API port `8080` (exposed via `ClusterIP` `Service`) and internal management port `8081` (`/health/live`, `/health/ready`, `/metrics` only) via `ASPNETCORE_HTTP_PORTS="8080;8081"` and `Bridge__ManagementPort="8081"`.
- Strict `AllowedHosts` host filtering on public traffic (`AllowedHosts: "acme-bridge.example.com"`, never `*` outside `Development`).
- Explicit `NetworkPolicy` ingress `from:` selectors (`:8080` from `cloudflared`, `:8081` from `monitoring`/`prometheus`) and `:443` egress excluding private, loopback, link-local IMDS, and CGNAT CIDRs.

### Step 1: Provision the Secret in the Client Namespace

Never commit plaintext secrets to Git. Sync the secret from **Azure Key Vault** (via Secrets Store CSI Driver or External Secrets Operator) so a Kubernetes `Secret` named `bridge-<client>-genesys-secrets` exists in the client namespace with these keys:

- `genesys-client-id`
- `genesys-client-secret`
- `genesys-webhook-secret` (minimum 16 characters; rotate periodically, for example every 90 days)
- `correlation-secret` (minimum 16 characters, recommended to decouple correlation signing from `genesys-webhook-secret`; when rotating during a low-traffic window, also inject `Bridge__PreviousCorrelationSecret` until active conversations drain)

For an isolated test cluster where Key Vault CSI is not yet installed, create the secret imperatively from environment variables in memory (without saving to disk or shell history):

```bash
kubectl create namespace bridge-acme

kubectl -n bridge-acme create secret generic bridge-acme-genesys-secrets \
  --from-literal=genesys-client-id="$GENESYS_CLIENT_ID" \
  --from-literal=genesys-client-secret="$GENESYS_CLIENT_SECRET" \
  --from-literal=genesys-webhook-secret="$GENESYS_WEBHOOK_SECRET" \
  --from-literal=correlation-secret="$CORRELATION_SECRET"
```

### Step 2: Configure Bot Authentication to Entra ID

Choose the authentication option that matches your cluster:

- **AKS Workload Identity (default in the example manifest):** add a **Federated Identity Credential** on your UAMI or Single-Tenant Bot App Registration trusting your AKS OIDC issuer URL with subject `system:serviceaccount:bridge-acme:teams-genesys-bridge` and audience `api://AzureADTokenExchange`. Keep `AzureAd__ClientCredentials__0__SourceType=SignedAssertionFilePath`.
- **Bare-metal / k3s production (RSA PEM or PFX certificate):** mount a Kubernetes `Secret` containing your RSA certificate read-only at `/run/secrets/bot-cert`, set `AzureAd__ClientCredentials__0__SourceType=Path` and `AzureAd__ClientCredentials__0__CertificateDiskPath=/run/secrets/bot-cert/bot-cert.pem` (and optionally `AzureAd__ClientCredentials__0__CertificatePassword` from a Secret if encrypted).
- **k3s / quick testing (Client Secret):** add `bot-client-secret` to `bridge-acme-genesys-secrets`, set `AzureAd__ClientCredentials__0__SourceType=ClientSecret`, and inject `AzureAd__ClientCredentials__0__ClientSecret` via `secretKeyRef`.

### Step 3: Apply the Manifest

Copy [deploy/k8s/bridge-client.example.yaml](../deploy/k8s/bridge-client.example.yaml) to a client-specific file, replace the placeholder GUIDs (`AzureAd__ClientId`, `AzureAd__TenantId`, `Bridge__AllowedTenantId`, `Bridge__Genesys__IntegrationId`), `AllowedHosts`, `NetworkPolicy` selectors if your namespace labels differ, and pinned image reference, then apply (note: native `lifecycle.preStop.sleep` requires **Kubernetes 1.30+**, remove the `lifecycle` block on older clusters):

```bash
kubectl apply -f deploy/k8s/bridge-client.example.yaml
kubectl -n bridge-acme rollout status deployment/teams-genesys-bridge
```

### Step 4: Expose Only the Two Public API Paths

#### Option A: Cloudflare Tunnel (Default / ClusterIP Only)
Point your `cloudflared` tunnel to the internal ClusterIP service `http://teams-genesys-bridge.bridge-acme.svc.cluster.local:8080` and enforce these rules:

1. Route **only** `/api/messages` and `/api/genesys/webhook` (return `404` for everything else so `/health/live`, `/health/ready`, and `/metrics` stay on port `8081` and never leak externally).
2. In Cloudflare WAF, skip *Bot Fight Mode* and *Managed Challenge* for `/api/messages` and `/api/genesys/webhook`.

Example `cloudflared` ingress snippet:

```yaml
ingress:
  - hostname: acme-bridge.example.com
    path: ^/api/(messages|genesys/webhook)$
    service: http://teams-genesys-bridge.bridge-acme.svc.cluster.local:8080
  - hostname: acme-bridge.example.com
    service: http_status:404
  - service: http_status:404
```

#### Option B: Standard Kubernetes TLS Ingress
If you prefer a standard Ingress controller instead of Cloudflare Tunnel, apply an `Ingress` with mandatory TLS (`tls` block) and origin protection (for example `nginx.ingress.kubernetes.io/whitelist-source-range` and/or Cloudflare Authenticated Origin Pulls mTLS) exposing only exact API paths:

```yaml
apiVersion: networking.k8s.io/v1
kind: Ingress
metadata:
  name: teams-genesys-bridge
  namespace: bridge-acme
  annotations:
    nginx.ingress.kubernetes.io/whitelist-source-range: "<trusted-proxy-or-cloudflare-cidrs>"
spec:
  ingressClassName: nginx
  tls:
    - hosts:
        - acme-bridge.example.com
      secretName: acme-bridge-tls
  rules:
    - host: acme-bridge.example.com
      http:
        paths:
          - path: /api/messages
            pathType: Exact
            backend:
              service:
                name: teams-genesys-bridge
                port:
                  number: 8080
          - path: /api/genesys/webhook
            pathType: Exact
            backend:
              service:
                name: teams-genesys-bridge
                port:
                  number: 8080
```

---

## 3. Standalone Container (`docker` / `podman`) Without Kubernetes

For single-VM deployments or early feasibility testing outside AKS (note: outside AKS Workload Identity, authenticate the bot using a mounted certificate or local secret via `AzureAd__ClientCredentials` in your untracked `.env` file, and set `AllowedHosts` to your public hostname):

1. Create an untracked `.env` file (ignored by `.gitignore`) with `chmod 600 .env`:
   ```ini
   ASPNETCORE_ENVIRONMENT=Production
   ASPNETCORE_HTTP_PORTS=8080;8081
   AllowedHosts=acme-bridge.example.com
   DOTNET_EnableDiagnostics=0
   AzureAd__ClientId=00000000-0000-0000-0000-000000000001
   AzureAd__TenantId=00000000-0000-0000-0000-000000000002
   AzureAd__ClientCredentials__0__SourceType=ClientSecret
   AzureAd__ClientCredentials__0__ClientSecret=<bot-secret-for-non-aks-only>
   Bridge__AllowedTenantId=00000000-0000-0000-0000-000000000003
   Bridge__ManagementPort=8081
   Bridge__Genesys__ApiBaseUrl=https://api.mypurecloud.ie
   Bridge__Genesys__LoginBaseUrl=https://login.mypurecloud.ie
   Bridge__Genesys__IntegrationId=00000000-0000-0000-0000-000000000004
   Bridge__Genesys__ClientId=<genesys-oauth-client-id>
   Bridge__Genesys__ClientSecret=<genesys-oauth-client-secret>
   Bridge__Genesys__WebhookSecret=<min-16-char-hmac-secret>
   Bridge__Genesys__WebhookReplayWindowSeconds=300
   Bridge__Genesys__RequireWebhookTimestamp=false
   Bridge__CorrelationSecret=<min-16-char-correlation-secret>
   ```

2. Run the hardened container bound strictly to `127.0.0.1:8080` (and optionally `127.0.0.1:8081:8081` for local health/metrics checks):
   ```bash
   docker run -d \
     --name bridge-acme \
     --restart unless-stopped \
     --user 1654:1654 \
     --read-only \
     --cap-drop ALL \
     --security-opt no-new-privileges \
     --env-file .env \
     -p 127.0.0.1:8080:8080 \
     -p 127.0.0.1:8081:8081 \
     ghcr.io/dbash13/teams-genesys-bridge:0.1.4
   ```

3. Expose `http://127.0.0.1:8080` through `cloudflared` (or a local TLS reverse proxy) routing only `/api/messages` and `/api/genesys/webhook`. Keep `127.0.0.1:8081` internal only.
