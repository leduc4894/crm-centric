import type { components } from '../../../sdks/typescript/crm/schema.js';

type Capability = components['schemas']['DirectActionDeliveryCapability'];
const omitted: Capability = {};
const deliveryOnly: Capability = { deliveryGuarantee: 'receiver_idempotent', dedupRetentionSeconds: 86400 };
const completionOnly: Capability = { completionGuarantee: 'synchronous_effect' };
// @ts-expect-error Unknown guarantee must remain unsupported by the generated SDK.
const badGuarantee: Capability = { deliveryGuarantee: 'unknown' };
// @ts-expect-error Unknown completion capability must remain unsupported.
const badCompletion: Capability = { completionGuarantee: 'unknown' };
void [omitted, deliveryOnly, completionOnly, badGuarantee, badCompletion];

type PermanentCapability = components['schemas']['DirectActionPermanentDedupCapability'];
const permanent: PermanentCapability = { mode: 'receiver_permanent_dedup_v1' };
// @ts-expect-error The explicit permanent mode is required.
const missingPermanent: PermanentCapability = {};
// @ts-expect-error Finite-retention capability cannot be treated as permanent.
const finiteAsPermanent: PermanentCapability = { mode: 'receiver_idempotent' };
// @ts-expect-error Older v2 clients cannot accept a new guarantee enum value.
const permanentAsV2: Capability = { deliveryGuarantee: 'receiver_permanent_dedup_v1' };
void [permanent, missingPermanent, finiteAsPermanent, permanentAsV2];
