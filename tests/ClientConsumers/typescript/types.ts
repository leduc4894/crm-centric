import type { components, operations } from '@crm-centric/crm-client';
type ActionPage = operations['listDirectActionDeliveries']['responses'][200]['content']['application/json'];
const actionPage: ActionPage = { items: [], nextCursor: null };
// @ts-expect-error Cursor presence is required, even on the last page.
const invalidActionPage: ActionPage = { items: [] };
// @ts-expect-error Delivery status pages never contain action payloads.
const actionPageWithPayload: ActionPage = { items: [], nextCursor: null, payload: {} };
void [actionPage, invalidActionPage, actionPageWithPayload];
type Create = components['schemas']['CreateContact'];
type Update = components['schemas']['UpdateContact'];
type Rule = components['schemas']['AutomationRule'];
const create: Create = { displayName: 'sample', email: null };
const update: Update = { phone: null };
// @ts-expect-error displayName is required
const missing: Create = { email: null };
// @ts-expect-error unknown contact properties are not part of the contract
const extra: Create = { displayName: 'sample', tenant_id: 'sample' };
// @ts-expect-error displayName cannot be null
const invalid: Update = { displayName: null };
const rule: Rule = {ruleId: 'sample', version: 1, triggerEventType: 'crm.contact.created.v1', condition: {field: '/data/score', op: 'eq', value: null}, actions: [{type: 'module.send.v1', installationId: '00000000-0000-4000-8000-000000000001', input: {extra: 42}}]};
void [create, update, missing, extra, invalid, rule];

type ConditionalHeaders = operations['createContact']['parameters']['header'];
const upsertHeaders: ConditionalHeaders = { 'X-Tenant-Id': '00000000-0000-4000-8000-000000000001', 'If-Match': '"v1"', 'X-Contact-Id': '00000000-0000-4000-8000-000000000001' };
void upsertHeaders;

import { createApiClient } from '@crm-centric/crm-client';
const client = createApiClient('https://example.invalid');
void client.GET('/api/v1/contacts', { params: { header: { 'X-Tenant-Id': '00000000-0000-4000-8000-000000000001' }, query: { limit: 20, cursor: 'opaque', q: 'literal', tagId: '00000000-0000-4000-8000-000000000001', updatedSince: '2026-01-01T00:00:00Z' } } });

const id = '00000000-0000-4000-8000-000000000001';
const headers = { 'X-Tenant-Id': id, 'If-Match': '"v1"' };
void client.GET('/api/v1/tags', { params: { header: headers, query: { cursor: 'opaque', limit: 1 } } });
void client.POST('/api/v1/custom-fields', { params: { header: headers }, body: { key: 'due', displayName: 'Due', dataType: 'date' } });
void client.PUT('/api/v1/contacts/{id}/fields/{fieldId}', { params: { path: { id, fieldId: id }, header: headers }, body: { value: null } });
void client.DELETE('/api/v1/contacts/{id}/tags/{tagId}', { params: { path: { id, tagId: id }, header: headers } });

// A separately packaged consumer can use the additive retirement contract.
type Retirement = components['schemas']['DirectConnectionRetirement'];
const activeRetirement: Retirement = { connectionId: id, retiredAt: null, version: 1 };
const retired: components['schemas']['DirectConnectionRetirementReceipt'] = { connectionId: id, retiredAt: '2026-12-03T00:00:00Z', version: 2 };
// @ts-expect-error a successful retirement receipt always has a timestamp
const invalidReceipt: components['schemas']['DirectConnectionRetirementReceipt'] = { connectionId: id, retiredAt: null, version: 2 };
void invalidReceipt;
// @ts-expect-error receipt is closed
const extraRetirement: Retirement = { connectionId: id, retiredAt: null, version: 1, state: 'retired' };
// @ts-expect-error version is required
const incompleteRetirement: Retirement = { connectionId: id, retiredAt: null };
void [activeRetirement, retired, extraRetirement, incompleteRetirement];
void client.POST('/api/v1/integrations/connections/{id}/retire', { params: { path: { id }, header: headers } });
void client.GET('/api/v1/integrations/connections/{id}/retirement', { params: { path: { id } } });

void client.GET('/api/v1/integrations/event-reviews', { params: { header: headers, query: { limit: 1 } } });
void client.POST('/api/v1/integrations/event-reviews/{inboxId}/attach', {
  params: { path: { inboxId: id }, header: headers }, body: { contactId: id }
});
const eventReview: components['schemas']['DirectEventReview'] = {
  inboxId: id, connectionId: id, source: 'mailto:catalog@example.test', type: 'registered.catalog@example.test', occurredAt: '2026-12-03T00:00:00Z', state: 'review'
};
void eventReview;

// A v2 action capability can omit either defaulted guarantee on the wire.
type ActionCapability = components['schemas']['DirectActionDeliveryCapability'];
const defaultCapability: ActionCapability = {};
const receiverCapability: ActionCapability = { deliveryGuarantee: 'receiver_idempotent', dedupRetentionSeconds: 86400 };
const synchronousCapability: ActionCapability = { completionGuarantee: 'synchronous_effect' };
// @ts-expect-error Unknown guarantee is not a supported capability.
const unknownGuarantee: ActionCapability = { deliveryGuarantee: 'other' };
// @ts-expect-error Unknown completion capability is not supported.
const unknownCompletion: ActionCapability = { completionGuarantee: 'other' };
void [defaultCapability, receiverCapability, synchronousCapability, unknownGuarantee, unknownCompletion];
