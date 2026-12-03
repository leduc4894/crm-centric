# Direct connection event ingress

The direct-event API contract is additive. Compatibility and production deployment remain subject to their existing review and acceptance gates.

This additive protocol applies to `POST /api/v1/integrations/direct-events` for direct connections. The [installation webhook v1](WEBHOOK-PROTOCOL.md) remains a separate protocol; existing sender credentials and signatures are not interchangeable. See the [OpenAPI contract](crm-api.openapi.yaml) and [event envelope schema](direct-event.schema.json). Deployment and P0 acceptance remain subject to their existing gates.

## Transport and signature

Use TLS, `Content-Type: application/cloudevents+json`, UTF-8 without BOM, no compression (`Content-Encoding` absent or `identity`) and a body of at most 256 KiB. Send exactly one value for each of `X-Connection-Id` (canonical lowercase UUID), `X-Webhook-Key-Id` (`[A-Za-z0-9_-]{1,64}`), `X-Event-Id` (`[A-Za-z0-9._:-]{1,128}`), `X-Event-Timestamp` (canonical unsigned Unix seconds), `X-Event-Schema-Version` (canonical positive decimal, at most nine digits), and `X-Event-Signature` (`v1=` followed by 64 lowercase hexadecimal digits). Header values cannot contain padding, CR or LF. The original raw target must exactly match the path above, without a query or alternate encoding; automatic forwarded headers are not a trusted-original-target contract.

Compute HMAC-SHA256 using the connection's 32-byte inbound key. Sign the UTF-8 bytes of the following eight lines, each terminated by LF, followed immediately by the exact request body bytes:

```text
crm-direct-webhook-v1
POST
/api/v1/integrations/direct-events
<X-Connection-Id>
<X-Webhook-Key-Id>
<X-Event-Timestamp>
<X-Event-Id>
<X-Event-Schema-Version>
```

Use lowercase hexadecimal for the signature. The delivery timestamp must be within 300 seconds of the server clock, inclusive. Sender retries preserve the exact body, event ID and schema version, but use a fresh timestamp and the current key. The credential binding, not the body, supplies the tenant. Rotation and revocation immediately fence the predecessor; there is no overlap for direct credentials. Unknown binding and incorrect MAC return the same public authentication error.

## Admission and retry

The body is the closed six-property event envelope, with `id` equal to `X-Event-Id`. For a new identity the active connection catalog pins source, type, schema version, data schema and email pointer. Intake does not require an existing contact and never creates or merges one. A future workflow decides whether and how to resolve a contact.

An accepted identity is scoped by tenant, connection, source and event ID. The server commits the encrypted inbox, subscription snapshot and destination work in one PostgreSQL transaction before returning `202 {"inboxId": ..., "status": "accepted"}`. A matching retry returns the original receipt with `status: "duplicate"`, even if the catalog is later inactive or the payload has been purged; different raw bytes or schema version return `409 EVENT_ID_CONFLICT`. An unknown database commit outcome is `503 INGEST_UNAVAILABLE`; retry the original identity and bytes. A `202` does not mean a workflow has completed. Open work is retained for recovery and absence of a consumer is not completion.

## Review provenance

An active tenant owner or admin with the integration installation scope and contact read permission can list prepared reviews. The API displays the source and type strings exactly as configured in the catalog version pinned at admission. Catalog authors can put email addresses or other identifying text in these fields, and authorized reviewers will see that text. Event data and the email extracted for candidate matching remain private. The optional candidate contains the contact ID and version.

## Errors and operational boundary

Errors use Problem Details with a safe reason token and correlation ID. Examples are `400 WEBHOOK_HEADER_INVALID`, `EVENT_SCHEMA_INVALID` or `EVENT_HEADER_ID_MISMATCH`; `401 WEBHOOK_AUTH_INVALID` or `WEBHOOK_TIMESTAMP_INVALID`; `403 CONNECTION_INACTIVE` or `EVENT_SCOPE_DENIED`; `409 EVENT_ID_CONFLICT`; `413 PAYLOAD_TOO_LARGE`; `415 CONTENT_TYPE_UNSUPPORTED`; `429 RATE_LIMITED`; and `503 INGEST_UNAVAILABLE`. Other closed application paths may return a more specific safe token. Do not log keys, signatures, raw payloads, tokens or connection strings. HTTP parsing failures rejected by the server before application middleware are outside the application response contract.

The operator maintains the OpenBao access policies for the three separated inbound, dedup and encryption identities. Startup checks do not establish continuous least-privilege proof. Missing configuration, an unavailable provider or database, or failed authority verification must not acknowledge a new event. Production OpenBao requires the separately approved patched release; actual-base compatibility and recovery/restore gates still apply; remote E2E uses an independent application over a direct connection, as specified in [ADR-027](../architecture/17-ADR-027-DIRECT-INTEGRATION-ACCEPTANCE.md).

## SDK usage and timestamp limitation

Sign and send exactly the same raw bytes. The .NET SDK provides `DirectEventSender`, which owns a TLS HTTP transport with automatic redirects disabled. Construct a new request for each retry using unchanged body bytes and event ID, the current key and a fresh timestamp. The lower-level `DirectEventSignedRequest.Create` only builds a signed request; its caller must use a trusted HTTP client with redirects disabled. The SDK generator intentionally omits the direct-event typed operation from both .NET and TypeScript clients because typed serialization does not preserve the exact signed bytes. TypeScript integrations send a raw signed HTTP request with redirects disabled; the TypeScript SDK does not currently provide a direct-event sender helper. Existing installation webhook v1 clients remain separate.

The runtime accepts the positive UTC leap seconds listed in its offline NIST-derived table through 2016, including equivalent offsets. The table requires an explicit update and tests when IERS announces a new leap second. Future announced leap seconds absent from the table and negative leap-second transitions are not yet supported; resolve this limitation before relying on those timestamps. Some JSON Schema `date-time` validators reject otherwise valid leap-second strings, so consumer support must be assessed separately. No release or full-RFC-3339 future-compatibility claim follows from the current table.
