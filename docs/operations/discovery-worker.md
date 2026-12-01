# Installation discovery worker

Run the Release build of `src/Platform.DiscoveryWorker` as its own process. Each invocation accepts one operator-selected tenant UUID, polls once, and exits. Schedule repeated invocations for every admitted cohort tenant. The scheduler can run multiple instances. Each reservation commits before HTTPS work and survives a worker crash. An expired lease makes the work eligible for another poll. Polling also closes exhausted requests. Five reservations or 15 minutes from the first reservation exhaust the budget.

Set `Integrations__InstallationProtocol=enabled` for the authorized cohort. Any other value disables the invocation. Supply the verifier login through the worker's secret configuration at `ConnectionStrings__DiscoveryVerifier`. Configure `Discovery__EventNamespaces` as a JSON object mapping module IDs to operator-assigned event namespaces. Omitted namespaces permit manifests without event declarations. Empty module IDs and null or blank namespace assignments stop the poll with DISCOVERY_CONFIGURATION_INVALID before it can reserve work. The production transport uses system TLS trust, pinned public addresses and same-origin HTTPS with redirects disabled. Certificate validation failure closes the request immediately with INSTALLATION_TLS_CERTIFICATE_INVALID. A dropped connection before certificate validation remains eligible for retry.

Private and on-premises addresses are denied. Operator-managed private-network allowlisting remains outstanding and blocks deployments that require discovery against those addresses.

Provision a dedicated PostgreSQL login through the operator's credential system. It requires database CONNECT, USAGE on schema platform and EXECUTE on these four routines:

```sql
platform.claim_install_discovery(uuid)
platform.discovery_anchors(text)
platform.reject_install_discovery(uuid,uuid,bigint,uuid,text,uuid,boolean)
platform.publish_install_discovery(uuid,uuid,bigint,uuid,bytea,jsonb,text,text,bytea,bigint,text,text,bytea,uuid)
```

Keep this login independent from the API process, schema owners, publisher operators and credential managers. The verifier requires no direct table privileges. Run migrator role validation after provisioning to detect privileges reachable from the application role. Current discovery can produce a pending approval or a correlated terminal failure. Activation requires the remaining approval and signed challenge work.

For rollback, disable new worker invocations and wait for or stop in-flight workers before switching cohorts to read-only. Retain the database and issued receipt URLs. Migration downgrade guards preserve spent attempts and trust evidence. A production rollout still requires consumer coordination, historical classification, recovery rehearsals and the official patched OpenBao image.
