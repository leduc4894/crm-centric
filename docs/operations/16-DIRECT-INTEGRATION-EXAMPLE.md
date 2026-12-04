# Direct integration example operation

These examples are for isolated synthetic environments only. Do not place production keys or personal data in example files, logs, arguments, or version control. Keep TLS verification enabled and follow the CRM direct connection policy; the examples do not authorize bypassing private-address, redirect, or authority checks.

## Trading

The sender uses `examples/direct-integration/trading/sender.py`. Its configuration is a JSON file containing `endpoint` (HTTPS plus the exact `/api/v1/integrations/direct-events` path), `connection_id` (canonical UUID), `key_id`, integer `schema_version`, and `secret_file`. The last path names a regular file readable only by its owner and containing exactly 32 raw key bytes. Configure the matching inbound credential and event catalog with source `trading`, type `example.trading.threshold-reached.v1`, version `1`, and email pointer `/email` through the authorized CRM operator flow. Use the schemas under `examples/direct-integration/contracts`.

Send a synthetic envelope on stdin, never as a command-line argument:

```sh
python3 examples/direct-integration/trading/sender.py enqueue --db "$TRADING_DB" < "$SYNTHETIC_EVENT_FILE"
python3 examples/direct-integration/trading/sender.py deliver --db "$TRADING_DB" --config "$TRADING_CONFIG"
python3 examples/direct-integration/trading/sender.py status --db "$TRADING_DB"
```

Each `deliver` call attempts at most one pending event. A timeout, HTTP 408, 429 or server error retains the event and persists exponential backoff capped at 300 seconds; retry through a subsequent invocation with the same configuration after the delay. Before it is due, `deliver` returns `waiting` without sending. The event bytes, ID, endpoint, connection and schema version are pinned before the first send. A credential rotation can change the configured key ID and secret file. A 202 with a valid accepted or duplicate receipt marks delivery accepted; a malformed receipt remains pending. Acceptance does not mean projection or a workflow completed. Authentication, policy and conflict responses stop a first attempt for operator investigation; after an earlier potentially sent attempt they leave the outcome pending. Status intentionally omits the event body and email. The outbox file must be a regular owner-only file inside an owner-controlled directory; a new outbox is created with mode 0600. For an existing test outbox, restrict its permissions before restarting. Do not change a pinned destination or schema to force a retry.

## LMS

The LMS configuration is JSON with `store`, `checkpoint`, `certificate`, `private_key`, `credentials_file`, `host`, and `port`. The credential file must be a regular owner-only file containing a JSON object mapping synthetic API keys to stable namespaces. The certificate and private key must match the server hostname trusted by CRM. Place the store and checkpoint in independent backup and failure domains; keeping them on the same temporary disk is useful only for local tests and does not establish restore continuity.

```sh
python3 examples/direct-integration/lms/receiver.py initialize --config "$LMS_CONFIG"
python3 examples/direct-integration/lms/receiver.py serve --config "$LMS_CONFIG"
```

Initialization is for new files only. The process accepts `POST /actions/grant` with one `X-API-Key`, one canonical UUID `Idempotency-Key`, and the pinned JSON input schema. Configure CRM's connection and action catalog with the approved HTTPS target, path and input/output schemas. Credential mapping comes from the LMS configuration, not the request body. Rotate the key by changing the protected mapping and restarting the process while preserving its namespace. A committed effect and tombstone return `200 {"status":"granted"}`; a changed body for the same namespace and action returns 409.

The checkpoint advances before an effect commit. A crash between these operations or a stale store restore leaves the checkpoint ahead and the receiver returns 503. Keep it offline until an operator has reconciled against an authoritative independent record and established continuity. One possible local recovery is to restore a known-good LMS store that independently matches the current checkpoint identity and sequence, then reconcile its effects against an authoritative record before restarting; if no such store and independent evidence exist, leave it unavailable. This example has no automatic repair command: do not delete, reset, or roll back the checkpoint to make a request succeed. A lost checkpoint, a checkpoint restored alongside the same old store, or a lock shared incorrectly across hosts cannot prove continuity. Permanent deduplication and real backup/restore procedures need independent receiver attestation and security review before any production use.

## Verification and cleanup

`tests/Examples/run-local.sh` runs local synthetic tests, including separate receiver processes and a local HTTPS sender. Use `tests/Examples/run-local.sh --crm` to additionally require Docker and the pinned .NET SDK and run the CRM integration filter; a missing dependency or failing authority/test fails the command. Set `CRM_DOTNET` to the pinned executable if it is not on `PATH`, and `CRM_INTEGRATION_ROOT` to a clean archive of the exact candidate if the workspace has inaccessible build artifacts. The CRM integration tests use test-only producer authority and separate PostgreSQL/OpenBao fixtures. Check their actual results before claiming end-to-end behavior. Test resources are scoped to each run; stop the processes you started before deleting their own temporary files. Preserve evidence needed for diagnosis. Remote independent-application E2E, production receiver attestation and coordinated restore are separate open gates under ADR-027 and ADR-029.

The sample payloads are `examples/direct-integration/contracts/trading-event.fixture.json` and `lms-grant-input.fixture.json`. They contain only synthetic data. Choose a new event ID for a new event; a retry must reuse the original file bytes and ID.

To run the focused CRM tests after the pinned .NET SDK and Docker prerequisites are available:

```sh
dotnet test tests/Integration -c Release --filter 'FullyQualifiedName~TradingIngressProcessTests|FullyQualifiedName~DirectSimulatedAppsTests'
```

These tests launch synthetic PostgreSQL and OpenBao containers and local HTTPS processes. The test transport uses a fixture-controlled network route for the local LMS while retaining TLS certificate validation; it is not evidence of real network deployment or approval to relax CRM's outbound policy. Provisioning the outbound credential in OpenBao and binding it to a connection uses test fixture authority; no production operator role or external integration is provisioned by the examples.

Sender timestamp validation supports a conservative subset of RFC 3339: it does not emit leap seconds. CRM has its own independently documented leap-second policy. The sender attempts delivery once per invocation and does not run an autonomous retry loop. A pending event can therefore wait indefinitely for a scheduled or operator-driven retry.

A sender invocation commits a 30-second claim and the immutable event binding before network I/O, allowing other events to be enqueued while HTTPS is slow. A process that dies may be retried after its claim expires; a resumed old request can still arrive and therefore must use the same event ID and bytes. A claim token prevents stale failures overwriting a later result, while an authenticated valid CRM receipt can settle the event as delivered. Once an earlier attempt might have sent, later rejection leaves the outcome pending for investigation rather than asserting non-delivery. The lease is a recovery mechanism, not proof that an old request stopped; a backward clock adjustment can delay recovery. Operators must schedule retries and investigate prolonged pending items.

Before upgrading an existing sender outbox to the claim-aware version, stop and verify termination of **all** older sender processes that can access that outbox, including suspended processes; retain the outbox and only then start the new version. Old binaries do not enforce claim tokens and must never run concurrently with the new version. Existing pinned rows with zero recorded attempts are treated as potentially sent.
