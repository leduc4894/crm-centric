# ADR-030: Finite receiver deduplication and old permits

Status: **BLOCKED — draft analysis, no new protocol or runtime authorization**. Complements [ADR-028](18-ADR-028-DIRECT-ACTION-DELIVERY-DRAFT.md) and [ADR-029](19-ADR-029-PERMANENT-RECEIVER-DEDUP-DRAFT.md).

A committed sender permit can be followed by arbitrary suspension, a lost commit acknowledgement, a delayed network request, clock rollback, or a receiver restore. An operator observing no effect cannot prove that an old request will never arrive. A socket-start deadline, sender lease, timeout or fence checked only by the sender therefore cannot establish at-most-once effects after finite dedup expiry.

| Candidate | Safety assessment |
| --- | --- |
| Timeout or sender lease alone | Rejected: a previously permitted worker or queued request can resume after expiry. |
| Receiver-enforced epoch | Potential research direction, not a proven protocol: authenticated tenant-scoped epoch and immutable action/method/path/body binding must be enforced atomically with the effect. Revocation must serialize with any transaction already past its check; an old transaction must not commit after a newer epoch is authorized unless the same action remains deduplicated. A durable authority must detect rollback of receiver fence and dedup state, fail closed on uncertainty, and preserve namespace across credential rotation. These obligations need an independently operated receiver, a versioned contract, restore protocol and security review. None is established here. |
| Permanent deduplication | Existing separately attested ADR-029 mode; this is not finite deduplication. |

For any proposed finite scheme, the receiver must reject every old request after dedup expiry, including one already admitted but paused before commit, or retain its dedup binding for the entire time such a request might still execute. An authority that itself can be restored to stale state cannot prove the fence without an independent continuity mechanism. Clock skew or rollback must not be used as evidence that old work is dead. Rotation must preserve authenticated namespace and durable fence; loss of continuity stops effects and retries. Restore must fail closed until authority and receiver continuity are independently established. No current contract specifies or verifies all these mechanisms, and no restore or independent security evidence has been supplied.

Decision: keep finite and unverified receivers fail-closed on uncertain outcomes; do not enable retry or `confirmed_not_applied` replay based on this draft. No schema, migration or rollback change is authorized by this analysis. A future proposal requires a versioned contract, precise atomicity and authority model, migration and rollback, consumer and real PostgreSQL/independent HTTPS receiver tests, and independent contract/security review before implementation or release.
