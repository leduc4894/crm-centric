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
