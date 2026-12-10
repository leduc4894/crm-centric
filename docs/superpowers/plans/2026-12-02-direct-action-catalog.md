# Direct connection action catalog implementation plan

> **For agentic workers:** Use superpowers:executing-plans; one coding agent and RED → GREEN. Preserve unrelated dirty work.

**Goal:** Allow a tenant administrator to register a fixed outbound API action for a direct connection without requiring a module or manifest.

**Architecture:** Immutable, versioned tenant-scoped catalog entries pin an allowed HTTP method, a conservative fixed relative path, input/output JSON Schemas and the input email pointer. Catalog is configuration only and never sends a request; future outbound delivery must separately check connection state, approved endpoint, SSRF policy, credentials, tenant, durable work and idempotency.

**Tech Stack:** .NET 10, PostgreSQL/Testcontainers, OpenAPI 3.1, existing bounded offline schema policy and React.

**Spec:** [Direct connection design](../specs/2026-12-01-wave-3-direct-connections-design.md); [credential design](../specs/2026-12-01-direct-connection-credentials-design.md).

## Constraints

- Owner/admin with `integrations.install`, verified tenant, immutable positive version, no arbitrary scripts, hostname, query, fragment, relative traversal or payload-controlled path. Initially permit ASCII unreserved path characters and slash only; reject `//`, dot segments, percent encoding and backslash. This intentionally conservative input grammar is documented; no claim that every external API is supported.
- Input/output schemas are draft 2020-12 with local references only, bounded traversal, no regex keywords, and no network fetch. Email pointer is a valid JSON Pointer relative to input. No payload/email is an identity or tenant authority. No automatic contact create/merge.
- Persist with FORCE RLS, composite foreign keys, safe rollback, audit in the same transaction and restricted checked functions. No endpoint performs outbound traffic. Activation may accept an active outbound API-key binding plus an action entry; existing inbound criteria remain valid. Credential operations and activation must serialize on the connection version.
- Contract-first, TDD and PostgreSQL Testcontainers. Existing outbound edits and pre-existing module work must not be included in commits. Client enum compatibility, SDK regeneration, security deferred and official OpenBao patch remain explicit gates.

## Tasks

1. Add consumer tests RED for action entry schema and PUT/GET contract; define schema, endpoints, statuses, limits and migration/coexistence ADR. Check actual-base and SDK compatibility as review-required when reported.
2. Add HTTP/PostgreSQL tests RED covering valid creation/read, source tenant isolation, scope/role, immutable version conflict, unsafe URL/path and remote/cyclic schema rejection, audit failure rollback and RLS/grants. Add forward migration, restricted functions and API; GREEN.
3. Extend activation with an independently configured outbound capability, guarded by the same row/version fence. Test inbound-only, outbound-only, missing credential, pending credential operations and disable races. No HTTP send.
4. Add a user-visible form for method/path, input email field and version; use safe default object schemas, test response validation and tenant selection reset. No generic arbitrary script or executable code.
5. Run focused contract, PG, UI and security tests, SDK generation and consumers, record review and unresolved gates. Commit only completed, reviewed files.
