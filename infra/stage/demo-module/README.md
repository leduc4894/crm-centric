# Independent DemoModule stage profile

This standalone Compose project uses a dedicated external PostgreSQL volume, database network and receiver. Its only host listener is HTTPS on loopback (default port 9443). The receiver can reach its issuer/gate through its outbound network. PostgreSQL has no published port and accepts remote connections only through TLS with a trusted client certificate for `demo_runtime`. The CRM services, network and volumes are separate. The intended HTTPS name is `moduledemo.ducinvest.com`.

## Inputs

Use an operator-owned absolute `DEMO_PROFILE_DIR` outside the checkout. Secrets arrive through read-only host mounts. Supply `DEMO_MODULE_IMAGE` from the independently built and verified receiver image (use an immutable deployment digest), the signed installation's exact `DEMO_INSTALLATION_ID` and `DEMO_MANIFEST_SHA256`. `DEMO_HTTPS_PORT` is optional. The profile fixes module ID to `com.example.demo`.

| Host path under the profile | Container identity | Contents |
| --- | --- | --- |
| `db/server.crt`, `db/server.key` | UID 999 | PostgreSQL server chain and private key with DNS SAN `module-db` and serverAuth usage |
| `db/client-ca.crt` | UID 999 | Trust root for the narrowly issued module DB client certificate |
| `receiver/tls.crt`, `receiver/tls.key` | UID 10001 | Receiver HTTPS chain and private key for `moduledemo.ducinvest.com` |
| `receiver/appsettings.json` | UID 10001 | Use `{}` for health/challenge with actions closed |
| `generation/challenge.key` | UID 10001 | Exactly 32 raw bytes from authenticated delivery of the approved generation |
| `receiver/db.crt`, `receiver/db.key`, `receiver/db-ca.crt` | UID 10001 | Runtime clientAuth certificate with CN `demo_runtime`, key and trust root for the module DB server |
| `receiver/database` | UID 10001 | Npgsql connection profile shown below, for the gated action profile |
| `receiver/gate.p12`, `receiver/gate-password` | UID 10001 | Gate mTLS client identity and separate password file with no trailing newline |

Directories must be traversable by the intended container UID. Use 0700 directories and 0600 private files, including the gate password, DB connection profile and delivered challenge key. Keep CA signing keys offline. Mount the actual generation directory returned by the authenticated delivery process. Verify the SSH account, host pin, binding, script, delivered key and mount ownership independently before starting a real receiver. Test fixtures create unrelated one-run credentials.

For the gated profile, the owner-private `receiver/database` file can contain this configuration. Authentication uses the client certificate. The profile contains file paths without a password.

```text
Host=module-db;Port=5432;Database=demo;Username=demo_runtime;SSL Mode=VerifyFull;Root Certificate=/run/receiver/db-ca.crt;SSL Certificate=/run/receiver/db.crt;SSL Key=/run/receiver/db.key
```

Only after independent issuer, gate and recovery checks, prepare `receiver/appsettings.json` from `receiver-actions.example.json` with the actual approved issuer, audience, client ID, JWKS URL and exact gate URL. The disabled profile makes actions return a correlated 503. An incomplete/malformed profile fails startup or denies the operation. A configured action requires a verified token, current positive mTLS gate decision and durable DB transaction. See the [module's runtime contract](../../../examples/demo-module/README.md) for trust roots, offline revocation evidence, JWKS and private network settings. This stage profile does not create a CRM binding, activate a client or authorize opening the gate.

## Database bootstrap and restart

Normal startup requires an existing external Docker volume named by `DEMO_DB_VOLUME` and a read-only provisioning record at the absolute host directory `DEMO_DB_WITNESS_DIR`. Keep that directory on independently managed durable storage outside the database volume, with its own custody, retention and recovery procedure. The DB container reads it as UID 999. Store the installation UUID, external volume name and PostgreSQL system identifier in independently retained operator inventory as well. A missing volume is never created by Compose. Missing/incomplete records, empty clusters, a different installation or a newly initialized cluster with the same installation UUID keep the DB listener closed.

For a genuinely new installation, verify the signed UUID and the intended, unused volume and witness names against operator inventory. No previous binding, data or reservation may exist. Create the dedicated empty external volume and a dedicated empty witness directory (UID 999, mode 0700) on the independently retained mount. The one-time bootstrap command is separate from normal startup:

```sh
docker compose -f infra/stage/demo-module/compose.yaml -f infra/stage/demo-module/first-install.yaml run --rm --no-deps module-db
```

Only the first-install override mounts the witness writable. Under an exclusive lock it durably reserves the installation before initdb. It creates the cluster using Unix peer authentication with no TCP listener, applies the module schema under a dedicated NOLOGIN owner, grants the cert-authenticated runtime login CONNECT, schema USAGE and function EXECUTE, and leaves the member table empty. After clean shutdown and volume sync it publishes and syncs the system identifier in the witness, then exits. Both operations first take a nonblocking exclusive lock on the mounted volume root itself. The shell holds the descriptor across private bootstrap and passes it through exec to the serving postmaster. A second container using the same storage fails with `DEMO_DB_VOLUME_BUSY` before reading or starting the cluster, including when it supplies a different witness. Use a Docker volume whose filesystem enforces flock across these containers on the same host. Normal `serve` also takes a shared witness lock, verifies the selected volume name, compares the identifier and checks the stored installation UUID before enabling TLS. A bootstrap crash may leave an incomplete witness or cluster. Preserve both for reconciliation. Repeating first-install against an existing reservation is refused.

A matching system identifier identifies the original PostgreSQL cluster lineage. A physical clone or older backup can carry the same identifier. Independent restore and security-history reconciliation remain necessary. If a volume or witness is missing after provisioning, recover/check the original inputs. Creating fresh inputs under the old installation would discard effects and replay history. Stop the receiver/DB while retaining the external volume, witness and operator files for rollback. Any image downgrade needs compatibility with the schema and PostgreSQL major version.

Validate a prepared configuration with `docker compose -f infra/stage/demo-module/compose.yaml config --quiet`. The local drill takes a locally built receiver image and creates uniquely named disposable containers, volume and TLS material. It verifies the receiver's HTTPS hostname, DB hostname and client identity, denied actions with zero effects, rejection of missing/empty/foreign volumes, and preservation of an explicitly fixture-seeded idempotency record across restart. Python optimization mode is rejected before the drill starts.

```sh
docker build -f infra/docker/DemoModule.Dockerfile -t crm-demo-receiver:drill .
python3 tests/Local/demo_stage_drill.py --image crm-demo-receiver:drill
```

The Compose file does not install a proxy route, issue a certificate, change DNS, publish a database endpoint or start any production worker. Before a separate approved rollout, verify the actual receiver server certificate chain/SAN from the proxy, the gate and issuer trust/revocation configuration, backup/restore and independent security history. Public DNS resolution alone does not establish any of these controls.

External readiness also requires PostgreSQL client certificate revocation evidence, a positive decision from the real gate, a receiver health probe beyond Compose service-start ordering and verified TLS/SNI plus the approved Host header on the actual proxy hop. The local drill checks its HTTPS hostname directly.

## Public release before installation

The version 1.0.0 manifest advertises the receiver's health and echo action. Publish the exact files `public/manifest.json` and `public/manifest.json.sig.json` at the site root, and the repository's `docs/contracts/demo-echo-input.schema.json` and `docs/contracts/demo-echo-output.schema.json` under `/schemas/`. The stage Caddy site serves only these four paths with GET/HEAD. The health, challenge and action paths return correlated HTTP 503 while installation is pending. These responses come from the proxy.

The publisher entry in `publisher-entry.json` is a proposal for the operator's current trust snapshot. Verify its key fingerprint independently and preserve existing publishers, namespaces and trust revision before any authorized update. Keep the release signing key with the publisher. The public host receives neither the signing key nor the trust proposal.

The current CRM web app has no installation-management screen. Use the authenticated installations API with an access token issued for the CRM audience, the `integrations.install` scope and the intended tenant administrator membership to request installation of `https://moduledemo.ducinvest.com/manifest.json`. Send the tenant through `X-Tenant-Id` and reuse the same canonical UUID `Idempotency-Key` after an unknown result. Record the returned installation UUID, signed manifest hash and later approved scope. Provision the DB only after the genuine installation binding is available. Start the receiver only after authenticated delivery of the exact generation key. Until the gate and recovery proofs are available, keep action authorization closed.


### Recorded stage enrollment

On 2026-11-30 the reviewed public release went live. The publisher public key derived from the operator custodian's private key verified the exact live manifest. The installation operator used the dedicated schema-owner migrator's `--installation-policy` mode over PostgreSQL VerifyFull after confirming both original revision-zero heads and empty history. Trust and egress advanced atomically to revision 1. Readback found one active publisher key (raw public key SHA-256 `58b8916ff068dbf5d9394adaa633b46eada58a8d3116928126f5749a38e738f1`), only the exact HTTPS module origin, zero namespaces and zero private networks. The two audit records share correlation `09179347-1a95-4b0c-98eb-940dd8bf97c9`.

The release directory on the VPS keeps the previous Caddyfile under `/opt/crm-demo-module/releases/cde481d/Caddyfile.before` and protected enrollment/forward-rollback profiles under its `operator` subdirectory. Rollback requires current revision 1/1 and the exact recorded heads; review any intervening installation work. The forward rollback publishes new empty trust and egress revisions and retains the original audit history. Operator enrollment alone does not create a tenant installation. At this check the tenant installation count for the exact manifest was zero and the receiver image was preloaded only.
