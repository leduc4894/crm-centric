import unittest
from pathlib import Path

import yaml


class DefaultOrganizationContractTests(unittest.TestCase):
    def test_authenticated_selector_free_lookup(self):
        api = yaml.safe_load((Path(__file__).resolve().parents[2] / "docs/contracts/crm-api.openapi.yaml").read_text())
        path = "/api/v1/organization/default"
        self.assertIn(path, api["paths"], "Missing default organization contract")
        item = api["paths"][path]
        op = item["get"]
        self.assertEqual([{"bearerAuth": []}], op.get("security", api["security"]))
        self.assertFalse(item.get("parameters"))
        self.assertFalse(op.get("parameters"))
        self.assertNotIn("requestBody", op)
        responses = op["responses"]
        for status in ("200", "401", "403", "503"):
            response = responses[status]
            self.assertEqual("no-store", response["headers"]["Cache-Control"]["schema"]["const"])
            self.assertTrue(response["headers"]["Cache-Control"]["required"])
            if status != "200":
                self.assertEqual("#/components/schemas/Problem",
                                 response["content"]["application/problem+json"]["schema"]["$ref"])
        schema_name = responses["200"]["content"]["application/json"]["schema"]["$ref"].split("/")[-1]
        schema = api["components"]["schemas"][schema_name]
        self.assertEqual({"id", "name", "status"}, set(schema["required"]))
        self.assertFalse(schema["additionalProperties"])
        self.assertEqual("uuid", schema["properties"]["id"]["format"])
        self.assertEqual("string", schema["properties"]["name"]["type"])
        self.assertEqual(["active"], schema["properties"]["status"]["enum"])
        self.assertIn("TENANT_ACCESS_DENIED", responses["403"]["description"])
        for reason in ("DEFAULT_ORGANIZATION_CONFIGURATION_INVALID", "IDENTITY_STORE_UNAVAILABLE"):
            self.assertIn(reason, responses["503"]["description"])
