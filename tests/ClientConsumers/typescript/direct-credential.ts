import type { components, operations } from '../../../sdks/typescript/crm/schema.js';

type Write = components['schemas']['direct-credential-write.schema'];
type Metadata = components['schemas']['DirectCredentialMetadata'];
type Headers = operations['putDirectCredential']['parameters']['header'];
const outbound: Write = { slot: 'outbound-api-key', value: 'synthetic-example' };
const inbound: Write = { slot: 'inbound-hmac', value: 'AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=' };
const headers: Headers = { 'X-Tenant-Id': '00000000-0000-4000-8000-000000000001', 'If-Match': '"v1"', 'Idempotency-Key': '00000000-0000-4000-8000-000000000002' };
const metadata: Metadata = { slot: 'inbound-hmac', version: 1, status: 'active', keyId: 'public-id' };
// @ts-expect-error Credential metadata must never contain the secret.
const leak: Metadata = { ...metadata, value: 'synthetic-example' };
// @ts-expect-error Only named slots are accepted.
const invalid: Write = { slot: 'arbitrary', value: 'synthetic-example' };
void [outbound, inbound, headers, metadata, leak, invalid];
