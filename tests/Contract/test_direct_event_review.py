from pathlib import Path
import unittest

import yaml
from jsonschema import Draft202012Validator


class DirectEventReviewContractTests(unittest.TestCase):
    api = yaml.safe_load((Path(__file__).resolve().parents[2] / "docs/contracts/crm-api.openapi.yaml").read_text())
    path = "/api/v1/integrations/event-reviews"

    def test_page_and_attach(self):
        get = self.api["paths"][self.path]["get"]
        post = self.api["paths"][self.path + "/{inboxId}/attach"]["post"]
        self.assertEqual({"Cursor", "Limit", "TenantContext"}, {p["$ref"].split("/")[-1] for p in get["parameters"]})
        self.assertIn("TENANT_CONTEXT_INVALID", get["responses"]["400"]["description"])
        self.assertNotIn("requestBody", get)
        self.assertIn({"$ref": "#/components/parameters/IfMatch"}, post["parameters"])
        for op in [get, post]:
            self.assertEqual(["integrations.install"], op["x-required-scopes"])
            self.assertIn("Cache-Control", op["responses"]["200"]["headers"])
            for status in (["400", "401", "403", "404", "409", "412", "428", "503"] if op is post else ["400","401","403","503"]):
                self.assertEqual("#/components/responses/Problem", op["responses"][status]["$ref"])
        for status, reason in [("409","EVENT_ALREADY_ATTACHED"),("412","VERSION_CONFLICT"),("428","PRECONDITION_REQUIRED"),("400","PRECONDITION_INVALID")]:
            self.assertIn(reason, post["responses"][status]["description"])

    def test_closed_review_without_subscription_or_candidate(self):
        schemas = self.api["components"]["schemas"]
        item = schemas["DirectEventReview"]
        self.assertEqual(set(item["properties"]), {"inboxId","connectionId","source","type","occurredAt","state","candidate"})
        row = dict(inboxId="00000000-0000-4000-a000-000000000001", connectionId="00000000-0000-4000-a000-000000000002",
                   source="source-" + "a"*32, type="type-" + "b"*32, occurredAt="2026-12-03T00:00:00Z", state="review")
        validate = Draft202012Validator(item)
        self.assertTrue(validate.is_valid(row))
        self.assertFalse(validate.is_valid({**row, "source":"mailto:person@example.test"}))
        self.assertFalse(validate.is_valid({**row, "type":"registered.person@example.test"}))
        for field in ["email", "payload", "credential", "tenantId"]:
            self.assertFalse(validate.is_valid({**row, field:"x"}))
        request = Draft202012Validator(schemas["AttachDirectEvent"])
        self.assertTrue(request.is_valid({"contactId":row["inboxId"]}))
        self.assertFalse(request.is_valid({"contactId":row["inboxId"], "tenantId":"x"}))
