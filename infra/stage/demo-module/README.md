# Independent DemoModule stage profile

This standalone Compose project owns a PostgreSQL cluster, volume, database network and receiver. Its only host listener is HTTPS on loopback (default port 9443). The receiver can reach its issuer/gate through its outbound network. PostgreSQL has no published port and accepts remote connections only through TLS with a trusted client certificate for `demo_runtime`. The CRM services, network and volumes are separate. The intended HTTPS name is `moduledemo.ducinvest.com`.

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

The pinned PostgreSQL image runs as UID 999. Before exposing TCP it starts a Unix-peer-only bootstrap server. For an empty project volume it creates an unpublished cluster, an installation-specific binding, a NOLOGIN schema owner and a limited runtime login with no password. It applies the independently shipped module schema, revokes public privileges and grants the runtime login only database CONNECT, schema USAGE and function EXECUTE. The member table starts empty. The operator provisions only members owned by this installation. The final server enforces certificate authentication, fsync, full-page writes and disabled parameter logging. Startup checks the single stored installation UUID. A changed UUID leaves the listener closed.

A bootstrap failure can leave `initializing-demo-cluster` in the dedicated volume. Inspect and reconcile it offline before retrying. An existing initialized cluster is preserved. An operational rollback stops the receiver/DB and retains this project's volume and host secrets. An image downgrade must be compatible with this schema and the PG major version. Keep the module backup and restoration procedure independent of CRM.

Validate a prepared configuration with `docker compose -f infra/stage/demo-module/compose.yaml config --quiet`. The local drill takes a locally built receiver image and creates uniquely named disposable containers, volume and TLS material. It verifies the receiver's HTTPS hostname, DB hostname and client identity, denial without the action profile, denied table reads, zero effects and restart binding checks.

```sh
docker build -f infra/docker/DemoModule.Dockerfile -t crm-demo-receiver:drill .
python3 tests/Local/demo_stage_drill.py --image crm-demo-receiver:drill
```

The Compose file does not install a proxy route, issue a certificate, change DNS, publish a database endpoint or start any production worker. Before a separate approved rollout, verify the actual receiver server certificate chain/SAN from the proxy, the gate and issuer trust/revocation configuration, backup/restore and independent security history. Public DNS resolution alone does not establish any of these controls.
