import base64
import json
import unittest
from pathlib import Path

from jsonschema import Draft202012Validator, FormatChecker


class OutboundReceiptContract(unittest.TestCase):
    def test_receiver_receipt_is_closed_and_binds_every_required_field(self):
        schemas = Path(__file__).resolve().parents[2] / "docs" / "contracts"
        schema = json.loads((schemas / "outbound-credential-receipt.schema.json").read_text())
        validator = Draft202012Validator(schema, format_checker=FormatChecker())
        uid = "9af637df-75c8-4730-a351-dd33dd1990ab"
        receipt = dict(version=1, operationId=uid, tenantId=uid, installationId=uid,
                       enrollmentRevision=1, purpose="panel", issuer="https://auth.example/realm",
                       clientId="crm-panel", audience="demo", scopes=["panel.read"],
                       nonce="a" * 64, tokenSha256="b" * 64, expiresAt=1700000300,
                       signature=base64.urlsafe_b64encode(bytes(64)).decode().rstrip("="))
        self.assertTrue(validator.is_valid(receipt))
        for field in receipt:
            with self.subTest(field=field):
                self.assertFalse(validator.is_valid({k: v for k, v in receipt.items() if k != field}))
        for patch in (dict(tenantId="tenant"), dict(purpose="both"), dict(scopes=[]),
                      dict(scopes=["panel.read", "panel.read"]), dict(tokenSha256="a" * 63),
                      dict(version=2), dict(signature="!"), dict(accessToken="unexpected")):
            with self.subTest(patch=patch):
                self.assertFalse(validator.is_valid(receipt | patch))
