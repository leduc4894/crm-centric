import unittest
from pathlib import Path

import yaml
from jsonschema import Draft202012Validator, FormatChecker

ROOT = Path(__file__).resolve().parents[2]
PATH = "/api/v1/integrations/installations"
ID = "00000000-0000-4000-8000-000000000001"


class InstallationReceiptTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.api = yaml.safe_load((ROOT / "docs/contracts/crm-api.openapi.yaml").read_text())
        cls.post = cls.api["paths"][PATH]["post"]

    def accepts(self, operation, status, value):
        schema = operation["responses"][status]["content"]["application/json"]["schema"]
        return Draft202012Validator({**schema, "components": self.api["components"]},
                                    format_checker=FormatChecker()).is_valid(value)

    def test_required_header_and_location(self):
        params = [self.api["components"]["parameters"][p["$ref"].split("/")[-1]]
                  if "$ref" in p else p for p in self.post["parameters"]]
        key, = [p for p in params if p["name"] == "Idempotency-Key"]
        self.assertTrue(key["required"])
        self.assertTrue(self.post["responses"]["202"]["headers"]["Location"]["required"])

    def test_receipt_detail_and_mixed_page(self):
        receipt = {"id": ID, "state": "discovered"}
        failure = {"id": ID, "state": "discovery_failed", "reasonToken": "FETCH_FAILED", "correlationId": ID}
        tombstone = {"id": ID, "state": "uninstalled"}
        full = dict(tombstone, moduleId="demo.module", version="1.0.0", manifestHash="0"*64,
                    requestedScopes=[], grantedScopes=[], lastHealthAt=None)
        self.assertTrue(self.accepts(self.post, "202", receipt))
        self.assertFalse(self.accepts(self.post, "202", full))
        detail = self.api["paths"][PATH + "/{id}"]["get"]
        for body in (receipt, failure, tombstone, full):
            self.assertTrue(self.accepts(detail, "200", body))
            self.assertFalse(self.accepts(detail, "200", dict(body, unexpected=True)))
        self.assertFalse(self.accepts(detail, "200", dict(full, state="discovered")))
        self.assertTrue(self.accepts(self.api["paths"][PATH]["get"], "200",
                                     {"items": [receipt, failure, tombstone, full], "nextCursor": "next"}))

    def test_challenge_known_answer(self):
        import hashlib
        import hmac
        import json
        fixture = ROOT / "docs/contracts/fixtures/installation-challenge-v1.json"
        self.assertTrue(fixture.is_file(), "public challenge vector required")
        vector = json.loads(fixture.read_text())
        request = vector["request"]
        fields = "tenantId installationId challengeId source keyId origin manifestHash nonce issuedAt expiresAt".split()
        lines = ["crm-install-proof-v1", *(str(request[name]) for name in fields)]
        frame = ("\n".join(lines) + "\n").encode("ascii")
        proof = lambda value: hmac.digest(bytes(range(32)), value, hashlib.sha256).hex()
        expected = "69f059a56f1cffe90f5523869bff676a18be012cd13c0fe5157443989d983c63"
        self.assertEqual(expected, proof(frame))
        self.assertEqual({"challengeId": request["challengeId"], "proof": expected}, vector["response"])
        self.assertNotEqual(expected, proof(frame[:-1]))
        for i in range(1, len(lines)):
            changed = lines.copy()
            changed[i] += "0"
            self.assertNotEqual(expected, proof(("\n".join(changed) + "\n").encode("ascii")))
        for member in ("request", "response"):
            schema = json.loads((ROOT / f"docs/contracts/installation-challenge-{member}.schema.json").read_text())
            validator = Draft202012Validator(schema, format_checker=FormatChecker())
            self.assertTrue(validator.is_valid(vector[member]))
            self.assertFalse(validator.is_valid(dict(vector[member], unknown=True)))

    def test_frozen_legacy_consumer(self):
        import json
        schema = json.loads((ROOT / "tests/Contract/fixtures/installation-before-adr022.json").read_text())
        legacy = Draft202012Validator(schema, format_checker=FormatChecker())
        active = dict(id=ID, state="active", moduleId="demo.module", version="1.0.0",
                      manifestHash="0"*64, requestedScopes=[], grantedScopes=[], lastHealthAt=None)
        pending = {"id": ID, "state": "discovered"}
        failed = dict(id=ID, state="discovery_failed", reasonToken="FETCH_FAILED", correlationId=ID)
        self.assertTrue(legacy.is_valid(active))
        self.assertFalse(legacy.is_valid(pending))
        self.assertFalse(legacy.is_valid(failed))
        self.assertFalse(all(legacy.is_valid(row) for row in [active, pending]))

    def test_conditional_mutation_surface(self):
        detail = self.api["paths"][PATH + "/{id}"]
        approve = self.api["paths"][PATH + "/{id}/approvals"]["post"]
        for operation in (detail["patch"], detail["delete"], approve):
            self.assertIn({"$ref": "#/components/parameters/IfMatch"}, operation["parameters"])
            for status in ("400", "412", "428"):
                self.assertIn(status, operation["responses"])
        self.assertNotIn("content", detail["delete"]["responses"]["204"])
        for operation in (detail["get"], detail["patch"], approve):
            etag = operation["responses"]["200"]["headers"]["ETag"]
            self.assertTrue(etag["required"])
            self.assertRegex('"v1"', etag["schema"]["pattern"])
            self.assertNotRegex('W/"v1"', etag["schema"]["pattern"])
