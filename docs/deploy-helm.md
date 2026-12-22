# Deploying with Helm (AKS, k3s, and Bare-Metal Kubernetes)

The published OCI Helm chart (`oci://ghcr.io/dbash13/charts/teams-genesys-bridge`) supports three Entra ID authentication modes (`botAuth.mode`) and two exposure modes (`exposure.mode`) without changing any application code.

---

## 1. Choose a Bot Authentication Mode (`botAuth.mode`)

| Mode | Best For | Secretless? | How It Authenticates to Entra ID |
|---|---|---|---|
| `workloadIdentity` *(default)* | **AKS** (or any cluster with public OIDC issuer) | Yes | Reads the projected OIDC token file (`SignedAssertionFilePath`). Works with UAMI or Single-Tenant App Registration. |
| `certificate` | **Bare-metal / k3s / EKS / GKE production** | No (cert rotation) | Mounts an RSA PEM or PFX certificate read-only from a Kubernetes `Secret` (`SourceType: Path`). |
| `clientSecret` | **k3s / quick testing** | No | Reads a client secret from `secrets.existingSecretName` (`SourceType: ClientSecret`). |

### Kubernetes Secret Key Naming Note

Kubernetes `Secret` keys may be lowercase or uppercase (for example `genesys-client-secret` or `GENESYS_CLIENT_SECRET`). By default the chart expects lowercase kebab-case keys and maps them to .NET environment variables (`Bridge__Genesys__ClientSecret`, etc.). You can customize every key name under `secrets.keys.*` in your client values file.

---

## 2. Mode A: AKS with Workload Identity (Default, Secretless)

1. Configure a **Federated Identity Credential** on your UAMI or Single-Tenant Bot App Registration trusting your AKS OIDC issuer with subject `system:serviceaccount:bridge-acme:teams-genesys-bridge` and audience `api://AzureADTokenExchange`.
2. Sync the 4 Genesys/correlation secrets from Azure Key Vault into `bridge-acme-genesys-secrets` (using External Secrets Operator or Key Vault CSI Driver), or create the secret imperatively for staging:

```bash
kubectl create namespace bridge-acme

kubectl -n bridge-acme create secret generic bridge-acme-genesys-secrets \
  --from-literal=genesys-client-id="$GENESYS_CLIENT_ID" \
  --from-literal=genesys-client-secret="$GENESYS_CLIENT_SECRET" \
  --from-literal=genesys-webhook-secret="$GENESYS_WEBHOOK_SECRET" \
  --from-literal=correlation-secret="$CORRELATION_SECRET"
```

3. Deploy with `botAuth.mode: "workloadIdentity"` (the default in [example-client.values.yaml](../deploy/clients/example-client.values.yaml)):

```bash
helm upgrade --install bridge-acme oci://ghcr.io/dbash13/charts/teams-genesys-bridge \
  --version 0.1.4 \
  -n bridge-acme --create-namespace \
  -f ./acme.values.yaml \
  --set image.tag=0.1.4
```

---

## 3. Mode B: Bare-Metal / k3s Production with Certificate (`botAuth.mode=certificate`)

Use an RSA certificate (PEM or PFX; Entra ID accepts RSA keys only) uploaded to your Single-Tenant Bot App Registration in Entra ID:

1. Create the Genesys secret and the bot certificate secret in the client namespace:

```bash
kubectl create namespace bridge-acme

kubectl -n bridge-acme create secret generic bridge-acme-genesys-secrets \
  --from-literal=genesys-client-id="$GENESYS_CLIENT_ID" \
  --from-literal=genesys-client-secret="$GENESYS_CLIENT_SECRET" \
  --from-literal=genesys-webhook-secret="$GENESYS_WEBHOOK_SECRET" \
  --from-literal=correlation-secret="$CORRELATION_SECRET"

kubectl -n bridge-acme create secret generic bridge-acme-bot-cert \
  --from-file=bot-cert.pem=./bot-cert.pem
```

*(If your PEM/PFX key is encrypted with a password, add `--from-literal=bot-cert-password="$CERT_PASSWORD"` to `bridge-acme-genesys-secrets` and set `botAuth.certificate.passwordSecretKey: "bot-cert-password"`).*

2. Set `botAuth.mode: "certificate"` in `acme.values.yaml`:

```yaml
botAuth:
  mode: "certificate"
  certificate:
    existingSecretName: "bridge-acme-bot-cert"
    secretKey: "bot-cert.pem"

workloadIdentity:
  botClientId: "00000000-0000-0000-0000-000000000001"
  botHomeTenantId: "00000000-0000-0000-0000-000000000002"
```

3. Deploy with Helm:

```bash
helm upgrade --install bridge-acme oci://ghcr.io/dbash13/charts/teams-genesys-bridge \
  --version 0.1.4 \
  -n bridge-acme --create-namespace \
  -f ./acme.values.yaml \
  --set image.tag=0.1.4
```

---

## 4. Mode C: k3s / Quick Testing with Client Secret (`botAuth.mode=clientSecret`)

Fastest way to test in a single-node **k3s** cluster with a dedicated Cloudflare Tunnel connector:

1. Create the secrets (Genesys + bot client secret + Cloudflare tunnel token):

```bash
kubectl create namespace bridge-test

kubectl -n bridge-test create secret generic bridge-test-secrets \
  --from-literal=genesys-client-id="$GENESYS_CLIENT_ID" \
  --from-literal=genesys-client-secret="$GENESYS_CLIENT_SECRET" \
  --from-literal=genesys-webhook-secret="$GENESYS_WEBHOOK_SECRET" \
  --from-literal=correlation-secret="$CORRELATION_SECRET" \
  --from-literal=bot-client-secret="$BOT_CLIENT_SECRET"

kubectl -n bridge-test create secret generic bridge-test-cf-tunnel \
  --from-literal=tunnel-token="$CLOUDFLARE_TUNNEL_TOKEN"
```

2. Create `k3s-test.values.yaml`:

```yaml
replicaCount: 1

botAuth:
  mode: "clientSecret"

workloadIdentity:
  botClientId: "<single-tenant-bot-app-id>"
  botHomeTenantId: "<your-entra-tenant-id>"

bridge:
  allowedTenantId: "<client-teams-tenant-id>"
  genesys:
    apiBaseUrl: "https://api.mypurecloud.ie"
    loginBaseUrl: "https://login.mypurecloud.ie"
    integrationId: "<genesys-open-messaging-integration-id>"

secrets:
  existingSecretName: "bridge-test-secrets"
  keys:
    genesysClientId: "genesys-client-id"
    genesysClientSecret: "genesys-client-secret"
    genesysWebhookSecret: "genesys-webhook-secret"
    correlationSecret: "correlation-secret"
    botClientSecret: "bot-client-secret"

exposure:
  mode: "cloudflare"
  hostname: "test-bridge.example.com"
  cloudflare:
    deployConnector: true
    replicas: 1
    tunnelTokenSecretName: "bridge-test-cf-tunnel"

# Set to 0 if your k3s cluster is older than Kubernetes 1.30
preStopSleepSeconds: 5
```

3. Deploy:

```bash
helm upgrade --install bridge-test oci://ghcr.io/dbash13/charts/teams-genesys-bridge \
  --version 0.1.4 \
  -n bridge-test --create-namespace \
  -f ./k3s-test.values.yaml \
  --set image.tag=0.1.4
```

4. In Cloudflare Zero Trust, configure the tunnel public hostname to route **only** `/api/messages` and `/api/genesys/webhook` to `http://bridge-test-teams-genesys-bridge.bridge-test.svc.cluster.local:8080` (never `/health/*` or `/metrics`), and add a WAF skip rule for *Bot Fight Mode* / *Managed Challenge* on those two paths.

---

## 5. Switching Exposure Mode (`cloudflare` vs `ingress`)

- **Cloudflare Tunnel (default):** `exposure.mode: "cloudflare"` keeps the service as an internal `ClusterIP` on port `8080`. Set `exposure.cloudflare.deployConnector: false` when using a shared cluster `cloudflared`, or `true` to deploy a dedicated connector inside the release namespace.
- **Standard Kubernetes TLS Ingress:** set `exposure.mode: "ingress"`, `exposure.hostname`, `exposure.ingress.className`, and `exposure.ingress.tls.secretName`. The Ingress template exposes strictly `Exact` paths `/api/messages` and `/api/genesys/webhook`.
