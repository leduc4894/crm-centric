# Independent integration examples

Trading and LMS are separate Python processes with their own SQLite stores. Trading sends a signed direct event to CRM over HTTPS. LMS accepts an action over HTTPS, stores a synthetic grant and its deduplication tombstone atomically, and checks an independently managed continuity checkpoint. Neither example connects to CRM's database or imports CRM application code.

```mermaid
flowchart LR
  T[Trading process] -->|signed HTTPS event| C[CRM]
  C -->|HTTPS action| L[LMS process]
  T --- TO[(Trading outbox)]
  L --- LS[(LMS store)]
  L --- CK[(independent checkpoint)]
```

Run the local process and store tests from the repository root with `tests/Examples/run-local.sh`. The script needs the repository `.venv`, `jsonschema` from the pinned contract requirements and OpenSSL. It creates a temporary directory for test resources and removes it when empty. The default tests do not start CRM; add `--crm` to run the focused CRM integration tests too. Neither mode establishes P0 acceptance.

The CRM workflow engine is not simulated. A CRM test harness may produce an action using its internal authorized test capability; the examples do not expose such a producer as an API. Incoming events do not create contacts: an authorized operator uses the existing review flow. See the [operator runbook](../../docs/operations/16-DIRECT-INTEGRATION-EXAMPLE.md) for configuration and limitations.
