"""Installation API contract consumer; does not prove runtime behavior."""
import copy
import importlib.util
import json
from pathlib import Path
import unittest

import yaml
from jsonschema import Draft202012Validator, FormatChecker

ROOT = Path(__file__).resolve().parents[2]
API = ROOT / "docs/contracts/crm-api.openapi.yaml"
BASE = "/api/v1/integrations/installations"
ITEM = BASE + "/{id}"
INSTALL_ID = "75629fa8-bcb4-47d7-938f-393236a7cc01"
CORRELATION_ID = "e731e675-71c1-4bac-9ee7-c30cf3d9156e"
HASH = "a" * 64


class InstallationContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.api = yaml.safe_load(API.read_text(encoding="utf-8"))

    def test_bootstrap_permit_contract_separates_unknown_publisher_and_schema_consent(self):
        adr = (ROOT / "docs/architecture/13-ADR-023-INSTALLATION-CONTRACT.md").read_text(encoding="utf-8")
        for requirement in (
            "Bootstrap manifest and sidecar permits do not require a publisher key, namespace or schema consent",
            "current operator egress policy, active actor and lease",
            "same exact canonical origin",
            "Bootstrap permits do not establish publisher trust or authorize activation",
            "current publisher key, namespace and origin after signature verification",
            "If the operator egress authority is unavailable, bootstrap fails closed",
            "Bootstrap permit issuance holds the current operator policy head lock",
            "A policy revoke committed before issuance is observed",
            "After DNS and immediately before connecting, atomically consume the bootstrap permit",
            "recheck its expiry and all resolved IP addresses",
            "No network request is made inside the database transaction",
        ):
            self.assertIn(requirement, adr)

    def validate_body(self, operation, status, value):
        response = operation["responses"][status]
        schema = response["content"]["application/json"]["schema"]
        root = {"components": self.api["components"], **schema}
        return list(Draft202012Validator(root, format_checker=FormatChecker()).iter_errors(value))

    def validate_request(self, operation, value):
        schema = operation["requestBody"]["content"]["application/json"]["schema"]
        root = {"components": self.api["components"], **schema}
        return list(Draft202012Validator(root, format_checker=FormatChecker()).iter_errors(value))

    def operation(self, path, method):
        self.assertTrue(path in self.api["paths"], f"missing installation contract path {path}")
        self.assertIn(method, self.api["paths"][path])
        return self.api["paths"][path][method]

    def test_verified_health_and_grants_across_response_consumers(self):
        legacy_schema = json.loads((ROOT / "tests/Contract/fixtures/installation-v1-legacy-schemas.json").read_text())["installation"]
        old_consumer = Draft202012Validator(legacy_schema, format_checker=FormatChecker())
        path = ROOT / "tests/Contract/tools/installation_consumers.py"
        spec = importlib.util.spec_from_file_location("installation_consumers", path)
        consumer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(consumer)
        verified = {"id": INSTALL_ID, "phase": "active", "revision": 3,
                    "moduleId": "com.example.demo", "version": "1.0.0", "manifestHash": HASH,
                    "requestedScopes": ["contacts.read"], "requestedSchemaOrigins": [],
                    "requestedOrigins": ["https://module.example"], "schemas": [],
                    "grantedScopes": ["contacts.read"], "lastHealthAt": "2026-11-28T10:00:00Z"}
        for op in (self.operation(ITEM, "get"), self.operation(ITEM, "patch"),
                   self.operation(ITEM + "/approvals", "post")):
            with self.subTest(operation=op["operationId"]):
                self.assertFalse(self.validate_body(op, "200", verified))
                self.assertFalse(self.validate_body(op, "200", verified | {"lastHealthAt": "2026-11-28T10:00:00Z"}))
                self.assertTrue(self.validate_body(op, "200", {k:v for k,v in verified.items() if k != "lastHealthAt"}))
                self.assertTrue(self.validate_body(op, "200", {k:v for k,v in verified.items() if k != "grantedScopes"}))
                self.assertFalse(old_consumer.is_valid(verified), "legacy strict consumer still requires migration")
                self.assertEqual(("active", "2026-11-28T10:00:00Z"), consumer.new_installation_summary(verified))
        page = {"items": [verified], "nextCursor": None}
        self.assertFalse(self.validate_body(self.operation(BASE, "get"), "200", page))
        self.assertEqual([("active", "2026-11-28T10:00:00Z")], [consumer.new_installation_summary(item) for item in page["items"]])
        page["items"] = [{k:v for k,v in verified.items() if k != "lastHealthAt"}]
        self.assertTrue(self.validate_body(self.operation(BASE, "get"), "200", page))
        for phase in ("active", "degraded"):
            value = verified | {"phase": phase}
            self.assertTrue(self.validate_body(self.operation(ITEM, "get"), "200", {k:v for k,v in value.items() if k != "grantedScopes"}))
        for phase in ("pending_manifest", "uninstalled"):
            self.assertTrue(self.validate_body(self.operation(ITEM, "get"), "200", {"id": INSTALL_ID, "phase": phase, "revision": 1, "lastHealthAt": None}))

    def test_health_completion_required_for_active_and_degraded(self):
        get = self.operation(ITEM, 'get')
        pending = {"id": INSTALL_ID, "phase": "pending_approval", "revision": 2,
                   "moduleId": "com.example.demo", "version": "1.0.0", "manifestHash": HASH,
                   "requestedScopes": [], "requestedSchemaOrigins": [], "requestedOrigins": [],
                   "schemas": [], "lastHealthAt": None}
        self.assertFalse(self.validate_body(get, '200', pending))
        for phase in ('active', 'degraded'):
            value = pending | {"phase": phase, "grantedScopes": []}
            with self.subTest(phase=phase):
                self.assertTrue(self.validate_body(get, '200', value))
                self.assertFalse(self.validate_body(get, '200', value | {"lastHealthAt": "2026-11-28T10:00:00Z"}))

    def test_install_receipt_is_valid_before_manifest_fetch(self):
        post = self.operation(BASE, "post")
        receipt = {"installationId": INSTALL_ID, "status": "accepted",
                   "statusUrl": f"{BASE}/{INSTALL_ID}", "correlationId": CORRELATION_ID}
        errors = self.validate_body(post, "202", receipt)
        self.assertFalse(errors, "; ".join(error.message for error in errors))
        self.assertTrue(self.validate_body(post, "202", receipt | {"secret": "not-allowed"}))
        self.assertTrue(self.validate_body(post, "202", receipt | {"statusUrl": "https://attacker.example/"}))
        for field in receipt:
            with self.subTest(missing=field):
                self.assertTrue(self.validate_body(post, "202", {k: v for k, v in receipt.items() if k != field}))
        self.assertIn("Location", post["responses"]["202"].get("headers", {}))

    def test_legacy_consumer_incompatibility_is_visible(self):
        old = json.loads((ROOT / "tests/Contract/fixtures/installation-v1-legacy-schemas.json").read_text())
        receipt = {"installationId": INSTALL_ID, "status": "accepted",
                   "statusUrl": f"{BASE}/{INSTALL_ID}", "correlationId": CORRELATION_ID}
        self.assertFalse(Draft202012Validator(old["installation"]).is_valid(receipt))
        old_approval = {"manifestHash": HASH, "grantedScopes": ["contacts.read"]}
        self.assertTrue(Draft202012Validator(old["approval"]).is_valid(old_approval))
        self.assertTrue(self.validate_request(self.operation(ITEM + "/approvals", "post"), old_approval))

    def test_independent_old_and_new_install_consumers(self):
        path = ROOT / "tests/Contract/tools/installation_consumers.py"
        self.assertTrue(path.is_file(), "missing independent install consumers")
        spec = importlib.util.spec_from_file_location("installation_consumers", path)
        consumers = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(consumers)
        old = json.loads((ROOT / "tests/Contract/fixtures/installation-v1-legacy-schemas.json").read_text())
        legacy = {"id": INSTALL_ID, "moduleId": "com.example.demo", "version": "1.0.0", "manifestHash": HASH,
                  "state": "pending_approval", "requestedScopes": [], "grantedScopes": [], "lastHealthAt": None}
        receipt = {"installationId": INSTALL_ID, "status": "accepted",
                   "statusUrl": f"{BASE}/{INSTALL_ID}", "correlationId": CORRELATION_ID}
        self.assertTrue(consumers.legacy_accepts(old["installation"], legacy))
        self.assertFalse(consumers.legacy_accepts(old["installation"], receipt))
        self.assertEqual(INSTALL_ID, consumers.new_receipt_id(receipt))
        with self.assertRaises(ValueError):
            consumers.new_receipt_id(receipt | {"statusUrl": f"{BASE}/{CORRELATION_ID}"})
        with self.assertRaises(ValueError):
            consumers.new_receipt_id(receipt | {"statusUrl": "https://attacker.example/"})

    def test_independent_consumer_reads_verified_health_and_rejects_bad_snapshot(self):
        path = ROOT / "tests/Contract/tools/installation_consumers.py"
        spec = importlib.util.spec_from_file_location("installation_consumers", path)
        consumer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(consumer)
        verified = {"id": INSTALL_ID, "phase": "degraded", "revision": 7,
                    "moduleId": "com.example.demo", "version": "1.0.0", "manifestHash": HASH,
                    "requestedScopes": ["contacts.read"], "requestedSchemaOrigins": [],
                    "requestedOrigins": ["https://module.example"], "schemas": [],
                    "grantedScopes": ["contacts.read"], "lastHealthAt": "2026-11-28T10:00:00Z"}
        self.assertEqual(("degraded", "2026-11-28T10:00:00Z"), consumer.new_installation_summary(verified))
        for bad in ({k:v for k,v in verified.items() if k != "lastHealthAt"},
                    {k:v for k,v in verified.items() if k != "grantedScopes"},
                    verified | {"lastHealthAt": 42}, verified | {"lastHealthAt": None}):
            with self.assertRaises(ValueError):
                consumer.new_installation_summary(bad)

    def test_header_contract_rejects_bad_retry_and_preconditions(self):
        params = self.api["components"]["parameters"]
        idem_ref = params["InstallationIdempotencyKey"]["schema"]
        self.assertEqual(idem_ref, {"$ref": "#/components/schemas/InstallationIdempotencyKey"})
        idem = Draft202012Validator(self.api["components"]["schemas"]["InstallationIdempotencyKey"], format_checker=FormatChecker())
        etag = Draft202012Validator(params["IfMatch"]["schema"])
        self.assertTrue(idem.is_valid(INSTALL_ID))
        for value in (INSTALL_ID.upper(), "not-a-uuid", ""):
            self.assertFalse(idem.is_valid(value))
        self.assertTrue(etag.is_valid('"v1"'))
        for value in ('*', 'W/"v1"', '"v0"', 'v1', ''):
            self.assertFalse(etag.is_valid(value))
        for path, method in ((ITEM, 'patch'), (ITEM, 'delete'),
                             (ITEM + '/approvals', 'post'), (ITEM + '/egress-consents', 'post')):
            operation = self.operation(path, method)
            self.assertIn({"$ref": "#/components/parameters/IfMatch"}, operation['parameters'])
            for status in ('412', '428'):
                self.assertEqual({'$ref':'#/components/responses/Problem'}, operation['responses'][status])

    def test_breaking_sdk_has_new_package_versions(self):
        typescript = json.loads((ROOT / "sdks/typescript/crm/package.json").read_text())
        self.assertEqual("0.3.0", typescript["version"])
        dotnet = (ROOT / "sdks/dotnet/Crm.Client/Crm.Client.csproj").read_text()
        self.assertIn("<Version>3.0.0</Version>", dotnet)

    def test_install_has_idempotency_key_and_errors(self):
        post = self.operation(BASE, "post")
        parameters = post.get("parameters", [])
        references = [p.get("$ref") for p in parameters if "$ref" in p]
        parameters += [self.api["components"]["parameters"][ref.rsplit("/", 1)[-1]]
                       for ref in references if ref.startswith("#/components/parameters/")]
        matching = [p for p in parameters if p.get("name", "").lower() == "idempotency-key"]
        self.assertEqual(1, len(matching), "POST must expose exactly one Idempotency-Key header")
        self.assertEqual("header", matching[0]["in"])
        self.assertTrue(matching[0]["required"])
        for status in ("400", "401", "403", "409", "503"):
            self.assertIn(status, post["responses"])
        self.assertFalse(self.validate_request(post, {"manifestUrl": "https://module.example/manifest.json"}))
        self.assertTrue(self.validate_request(post, {"manifestUrl": "https://module.example/manifest.json", "tenantId": INSTALL_ID}))

    def test_get_can_represent_pending_before_manifest_fetch(self):
        get = self.operation(ITEM, "get")
        pending = {"id": INSTALL_ID, "phase": "pending_manifest", "revision": 1}
        errors = self.validate_body(get, "200", pending)
        self.assertFalse(errors, "; ".join(error.message for error in errors))
        self.assertIn("ETag", get["responses"]["200"].get("headers", {}))
        self.assertTrue(self.validate_body(get, "200", pending | {"secretRef": "not-allowed"}))
        self.assertTrue(self.validate_body(get, "200", pending | {"version": "1.0.0"}))

    def test_verified_release_version_is_distinct_from_revision(self):
        get = self.operation(ITEM, "get")
        verified = {"id": INSTALL_ID, "phase": "awaiting_egress_consent", "revision": 2,
                    "moduleId": "com.example.demo", "version": "1.0.0", "manifestHash": HASH, "lastHealthAt": None,
                    "requestedScopes": ["contacts.read"],
                    "requestedSchemaOrigins": ["https://schemas.example"],
                    "requestedOrigins": ["https://schemas.example", "https://actions.example"]}
        errors = self.validate_body(get, "200", verified)
        self.assertFalse(errors, "; ".join(error.message for error in errors))
        self.assertTrue(self.validate_body(get, "200", verified | {"version": 2}))
        self.assertTrue(self.validate_body(get, "200", verified | {"revision": "1.0.0"}))

    def test_verified_snapshot_requires_schemas_only_after_fetch(self):
        get = self.operation(ITEM, "get")
        verified = {"id": INSTALL_ID, "phase": "fetching_schemas", "revision": 2,
                    "moduleId": "com.example.demo", "version": "1.0.0", "manifestHash": HASH, "lastHealthAt": None,
                    "requestedScopes": ["contacts.read"], "requestedSchemaOrigins": [],
                    "requestedOrigins": ["https://actions.example"]}
        self.assertTrue(self.validate_body(get, "200", verified | {"schemas": []}),
                        "unverified schemas cannot appear while fetching")
        post_fetch = verified | {"phase": "pending_approval", "schemas": [
            {"uri": "https://module.example/schema.json?revision=2", "version": "1.0.0", "sha256": "b" * 64}]}
        errors = self.validate_body(get, "200", post_fetch)
        self.assertFalse(errors, "; ".join(error.message for error in errors))
        self.assertTrue(self.validate_body(get, "200", {k: v for k, v in post_fetch.items() if k != "schemas"}))

    def test_failed_state_requires_safe_reason_and_rejects_private_fields(self):
        get = self.operation(ITEM, "get")
        failure = {"id": INSTALL_ID, "phase": "failed", "revision": 2,
                   "reason": "MANIFEST_INVALID", "correlationId": CORRELATION_ID, "retryable": False}
        errors = self.validate_body(get, "200", failure)
        self.assertFalse(errors, "; ".join(error.message for error in errors))
        self.assertTrue(self.validate_body(get, "200", {k: v for k, v in failure.items() if k != "reason"}))
        self.assertTrue(self.validate_body(get, "200", failure | {"exception": "private"}))

    def test_list_can_describe_pending_and_verified_installations(self):
        operation = self.operation(BASE, "get")
        pending = {"id": INSTALL_ID, "phase": "pending_manifest", "revision": 1}
        verified = {"id": CORRELATION_ID, "phase": "pending_approval", "revision": 3,
                    "moduleId": "com.example.demo", "version": "1.0.0", "manifestHash": HASH, "lastHealthAt": None,
                    "requestedScopes": ["contacts.read"], "requestedSchemaOrigins": [],
                    "requestedOrigins": ["https://actions.example"], "schemas": []}
        page = {"items": [pending, verified], "nextCursor": None}
        errors = self.validate_body(operation, "200", page)
        self.assertFalse(errors, "; ".join(error.message for error in errors))
        self.assertTrue(self.validate_body(operation, "200", page | {"tenantId": INSTALL_ID}))

    def test_final_approval_shows_action_and_health_origins_even_with_same_origin_schema(self):
        get = self.operation(ITEM, "get")
        snapshot = {"id": INSTALL_ID, "phase": "pending_approval", "revision": 3,
                    "moduleId": "com.example.demo", "version": "1.0.0", "manifestHash": HASH, "lastHealthAt": None,
                    "requestedScopes": ["demo.echo"], "requestedSchemaOrigins": [],
                    "requestedOrigins": ["https://module.example", "https://actions.example", "https://health.example"],
                    "schemas": [{"uri": "https://module.example/schema.json", "version": "1.0.0", "sha256": "b" * 64}]}
        self.assertFalse(self.validate_body(get, "200", snapshot))
        self.assertTrue(self.validate_body(get, "200", {k: v for k, v in snapshot.items() if k != "requestedOrigins"}))

    def test_uninstall_before_verification_has_tombstone_without_fake_manifest(self):
        get = self.operation(ITEM, "get")
        tombstone = {"id": INSTALL_ID, "phase": "uninstalled", "revision": 3}
        self.assertFalse(self.validate_body(get, "200", tombstone))
        self.assertTrue(self.validate_body(get, "200", tombstone | {"version": "1.0.0"}))
        self.assertFalse(self.validate_body(get, "200", {"id": INSTALL_ID, "phase": "pending_manifest", "revision": 1}))
        self.assertFalse(self.validate_body(get, "200", {"id": INSTALL_ID, "phase": "failed", "revision": 2,
                                                         "reason": "MANIFEST_INVALID", "correlationId": CORRELATION_ID,
                                                         "retryable": False}))
        self.assertIn("ETag", get["responses"]["200"].get("headers", {}))
        delete = self.operation(ITEM, "delete")
        self.assertIn({"$ref": "#/components/parameters/IfMatch"}, delete.get("parameters", []))
        self.assertIn("204", delete["responses"])

    def test_uninstall_after_manifest_but_before_schemas_retains_metadata(self):
        get = self.operation(ITEM, "get")
        tombstone = {"id": INSTALL_ID, "phase": "uninstalled", "revision": 4,
                     "moduleId": "com.example.demo", "version": "1.0.0", "manifestHash": HASH, "lastHealthAt": None,
                     "requestedScopes": ["demo.echo"], "requestedSchemaOrigins": ["https://schemas.example"],
                     "requestedOrigins": ["https://module.example", "https://schemas.example"],
                     "schemasVerified": False}
        self.assertFalse(self.validate_body(get, "200", tombstone))
        self.assertTrue(self.validate_body(get, "200", tombstone | {"schemas": []}))
        verified = tombstone | {"schemasVerified": True, "schemas": [
            {"uri": "https://schemas.example/schema.json", "version": "1.0.0", "sha256": "b" * 64}]}
        self.assertFalse(self.validate_body(get, "200", verified))
        self.assertTrue(self.validate_body(get, "200", {k: v for k, v in verified.items() if k != "schemas"}))
        self.assertTrue(self.validate_body(get, "200", {k: v for k, v in tombstone.items() if k != "schemasVerified"}))

    def test_cross_origin_consent_requires_snapshot_and_precondition(self):
        consent = self.operation(ITEM + "/egress-consents", "post")
        self.assertIn({"$ref": "#/components/parameters/IfMatch"}, consent.get("parameters", []))
        for status in ("202", "400", "401", "403", "404", "409", "412", "428", "503"):
            self.assertIn(status, consent["responses"])
        body = {"manifestHash": HASH, "approvedOrigins": ["https://schemas.example"]}
        self.assertFalse(self.validate_request(consent, body))
        for bad in ({"approvedOrigins": body["approvedOrigins"]},
                    {"manifestHash": HASH}, body | {"tenantId": INSTALL_ID},
                    body | {"approvedOrigins": ["https://schemas.example", "https://schemas.example"]},
                    body | {"approvedOrigins": ["http://schemas.example"]},
                    body | {"approvedOrigins": ["https://schemas.example/path"]},
                    body | {"approvedOrigins": ["https://SCHEMAS.example"]}):
            with self.subTest(body=bad):
                self.assertTrue(self.validate_request(consent, bad))

    def test_final_approval_binds_schema_hashes_scopes_and_origins(self):
        approval = self.operation(ITEM + "/approvals", "post")
        self.assertIn({"$ref": "#/components/parameters/IfMatch"}, approval.get("parameters", []))
        body = {"manifestHash": HASH, "schemaHashes": ["b" * 64],
                "grantedScopes": ["contacts.read"], "approvedOrigins": ["https://schemas.example"]}
        errors = self.validate_request(approval, body)
        self.assertFalse(errors, "; ".join(error.message for error in errors))
        for field in body:
            with self.subTest(missing=field):
                bad = copy.deepcopy(body)
                del bad[field]
                self.assertTrue(self.validate_request(approval, bad))
        self.assertTrue(self.validate_request(approval, body | {"secretRef": "not-allowed"}))

    def test_mutations_require_etag_and_document_conflicts(self):
        for method in ("patch", "delete"):
            with self.subTest(method=method):
                operation = self.operation(ITEM, method)
                self.assertIn({"$ref": "#/components/parameters/IfMatch"}, operation.get("parameters", []))
                for status in ("400", "401", "403", "404", "409", "412", "428", "503"):
                    self.assertIn(status, operation["responses"])

    def test_challenge_wire_shapes_reject_extra_or_missing_fields(self):
        contracts = ROOT / "docs/contracts"
        for filename in ("installation-challenge-request.schema.json", "installation-challenge-response.schema.json"):
            with self.subTest(schema=filename):
                path = contracts / filename
                self.assertTrue(path.is_file(), f"missing challenge wire schema: {filename}")
                schema = json.loads(path.read_text(encoding="utf-8"))
                Draft202012Validator.check_schema(schema)
                challenge = {"challengeId": CORRELATION_ID, "installationId": INSTALL_ID,
                             "manifestHash": HASH, "source": "/modules/com.example.demo/installations/" + INSTALL_ID,
                             "nonce": "A" * 43, "expiresAt": 1795860000}
                if "response" in filename:
                    challenge["signature"] = "A" * 43
                validator = Draft202012Validator(schema, format_checker=FormatChecker())
                self.assertTrue(validator.is_valid(challenge))
                self.assertFalse(validator.is_valid(challenge | {"secret": "private"}))
                self.assertFalse(validator.is_valid(challenge | {"nonce": "A" * 42 + "B"}), "base64url must be canonical")
                for field in challenge:
                    self.assertFalse(validator.is_valid({k: v for k, v in challenge.items() if k != field}))

    def test_challenge_known_answer_binds_request_and_rejects_replay(self):
        path = ROOT / "tests/Contract/fixtures/installation-challenge-public.json"
        self.assertTrue(path.is_file(), "missing independent public test vector")
        vector = json.loads(path.read_text(encoding="utf-8"))
        self.assertEqual("PUBLIC TEST KEY - NEVER USE IN DEPLOYMENTS", vector["notice"])
        key = bytes.fromhex(vector["keyHex"])
        message = vector["response"]
        expected = vector["signature"]
        module_path = ROOT / "tests/Contract/tools/challenge_module_consumer.py"
        self.assertTrue(module_path.is_file(), "missing independent module challenge consumer")
        spec = importlib.util.spec_from_file_location("challenge_module_consumer", module_path)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        seen = set()
        self.assertEqual(message["signature"], module.sign_challenge(key, message))

        def verify(response, now, expected_binding):
            return module.verify_challenge(key, response, now, expected_binding, seen)

        self.assertEqual(expected, message["signature"])
        binding = {k: message[k] for k in ("installationId", "manifestHash", "source", "nonce")}
        for field, replacement in (("installationId", CORRELATION_ID), ("manifestHash", "b" * 64),
                                   ("source", "/wrong"), ("nonce", "B" * 42 + "A")):
            with self.subTest(tampered=field):
                self.assertFalse(verify(message | {field: replacement}, message["expiresAt"] - 1, binding))
        self.assertFalse(verify(message | {"signature": "A" * 43}, message["expiresAt"] - 1, binding))
        self.assertFalse(verify(message, message["expiresAt"], binding))
        self.assertTrue(verify(message, message["expiresAt"] - 1, binding))
        self.assertFalse(verify(message, message["expiresAt"] - 1, binding))

    def test_gate_requires_mutual_tls_and_strict_binding_fields(self):
        gate = self.operation("/api/v1/integrations/authorization-checks", "post")
        schemes = self.api["components"]["securitySchemes"]
        requirements = gate.get("security", [])
        self.assertTrue(requirements, "gate must specify receiver authentication")
        for requirement in requirements:
            self.assertTrue(any(schemes.get(name, {}).get("type") == "mutualTLS" for name in requirement),
                            "every alternative must require receiver mutual TLS")
        body = {"checkId": CORRELATION_ID, "actionRunId": INSTALL_ID, "actionId": "demo.echo.v1",
                "actionEndpoint": "https://module.example/actions/echo",
                "requestHash": HASH, "token": "opaque"}
        self.assertFalse(self.validate_request(gate, body))
        self.assertTrue(self.validate_request(gate, body | {"actionId": "not-a-versioned-action"}))
        for field in body:
            with self.subTest(missing=field):
                self.assertTrue(self.validate_request(gate, {k: v for k, v in body.items() if k != field}))
        for untrusted in ("tenantId", "installationId", "scope", "generation"):
            self.assertTrue(self.validate_request(gate, body | {untrusted: "forged"}))
        for status in ("200", "400", "401", "403", "503"):
            self.assertIn(status, gate["responses"])
        decision = {"checkId": CORRELATION_ID, "decision": "deny", "expiresAt": 1795860000,
                    "reason": "INTEGRATION_AUTH_DENIED", "correlationId": INSTALL_ID}
        self.assertFalse(self.validate_body(gate, "200", decision))
        self.assertTrue(self.validate_body(gate, "200", {k: v for k, v in decision.items() if k != "reason"}))
        self.assertTrue(self.validate_body(gate, "200", {k: v for k, v in decision.items() if k != "correlationId"}))
        self.assertTrue(self.validate_body(gate, "200", decision | {"reason": "UNKNOWN_INSTALLATION"}))
        self.assertTrue(self.validate_body(gate, "200", decision | {"secretRef": "private"}))
        self.assertTrue(self.validate_body(gate, "200", decision | {"decision": "maybe"}))

    def test_consumer_rejects_duplicate_json_fields_before_schema(self):
        path = ROOT / "tests/Contract/tools/strict_installation_consumer.py"
        self.assertTrue(path.is_file(), "missing independent strict consumer")
        spec = importlib.util.spec_from_file_location("strict_installation_consumer", path)
        consumer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(consumer)
        for payload in ('{"manifestHash":"a","manifestHash":"b"}',
                        '{"nested":{"nonce":"a","nonce":"b"}}', '{"expiresAt":NaN}'):
            with self.subTest(payload=payload):
                with self.assertRaises(ValueError):
                    consumer.parse_object(payload)
        self.assertEqual({"manifestHash": "a"}, consumer.parse_object('{"manifestHash":"a"}'))
        callbacks = (ROOT / "docs/contracts/MODULE-CALLBACKS.md").read_text()
        self.assertIn("Duplicate JSON properties are rejected at parsing", callbacks)

    def test_independent_consumer_canonical_origins(self):
        path = ROOT / "tests/Contract/tools/strict_installation_consumer.py"
        spec = importlib.util.spec_from_file_location("strict_installation_consumer_uri", path)
        consumer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(consumer)
        self.assertTrue(hasattr(consumer, "canonical_origin"), "consumer must check origin canonicalization")
        for origin in ("https://schemas.example", "https://schemas.example:444", "https://[2001:db8::1]"):
            with self.subTest(origin=origin):
                self.assertEqual(origin, consumer.canonical_origin(origin))
        for origin in ("http://schemas.example", "https://SCHEMAS.example", "https://schemas.example/",
                       "https://schemas.example:443", "https://schemas.example:65536", "https://schemas.example.",
                       "https://schemas.example@attacker.test", "https://schema.example?", "https://[::ffff:192.0.2.1]",
                       "https://127.000.0.1", "https://é.example", "https://schemas.example\\@evil.test"):
            with self.subTest(origin=origin):
                with self.assertRaises(ValueError):
                    consumer.canonical_origin(origin)

    def test_independent_consumer_manifest_identity_and_sidecar(self):
        path = ROOT / "tests/Contract/tools/strict_installation_consumer.py"
        spec = importlib.util.spec_from_file_location("strict_installation_consumer_manifest", path)
        consumer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(consumer)
        self.assertTrue(hasattr(consumer, "manifest_identity"), "consumer must define manifest URL identity")
        self.assertEqual("https://example.test/", consumer.manifest_identity("https://EXAMPLE.TEST:443"))
        self.assertEqual("https://example.test/a%2Fb", consumer.manifest_identity("https://example.test/a%2Fb"))
        self.assertNotEqual(consumer.manifest_identity("https://example.test/%7e"),
                            consumer.manifest_identity("https://example.test/%7E"))
        self.assertEqual("https://example.test/.sig.json", consumer.manifest_identity("https://example.test") + ".sig.json")
        for url in ("https://example.test/a?", "https://example.test/a#", "https://user@example.test/a",
                    "https://example.test:/a",
                    "https://example.test/a/../b", "https://example.test/a/%2e%2e/b",
                    "https://example.test/a%zz", "https://example.test/a\\b"):
            with self.subTest(url=url):
                with self.assertRaises(ValueError):
                    consumer.manifest_identity(url)

    def test_signed_schema_query_is_not_rewritten(self):
        path = ROOT / "tests/Contract/tools/strict_installation_consumer.py"
        spec = importlib.util.spec_from_file_location("strict_installation_consumer_schema", path)
        consumer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(consumer)
        self.assertTrue(hasattr(consumer, "schema_identity"), "consumer must preserve signed schema URI")
        uri = "https://schemas.example/activity.json?version=1&key=%7E&key=%7e"
        self.assertEqual(uri, consumer.schema_identity(uri))
        with self.assertRaises(ValueError):
            consumer.schema_identity(uri + "#fragment")

    def test_receiver_consumer_denies_wrong_action_endpoint_or_scope(self):
        path = ROOT / "tests/Contract/tools/strict_installation_consumer.py"
        spec = importlib.util.spec_from_file_location("strict_installation_consumer_action", path)
        consumer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(consumer)
        self.assertTrue(hasattr(consumer, "validate_action_binding"), "consumer must bind action authorization")
        snapshot = {"demo.echo.v1": {"endpoint": "https://module.example/actions/echo",
                                      "requiredScopes": ["demo.echo"]}}
        self.assertTrue(consumer.validate_action_binding(snapshot, "demo.echo.v1",
                                                        "https://module.example/actions/echo", ["demo.echo"]))
        self.assertFalse(consumer.validate_action_binding(snapshot, "demo.unknown.v1",
                                                         "https://module.example/actions/echo", ["demo.echo"]))
        self.assertFalse(consumer.validate_action_binding(snapshot, "demo.echo.v1",
                                                         "https://module.example/actions/delete", ["demo.echo"]))
        self.assertFalse(consumer.validate_action_binding(snapshot, "demo.echo.v1",
                                                         "https://module.example/actions/echo", ["contacts.read"]))


if __name__ == "__main__":
    unittest.main()
