"""Consumer contract for direct connection creation; not runtime authorization evidence."""
import copy
import json
from pathlib import Path
import unittest

from jsonschema import Draft202012Validator, FormatChecker

SCHEMA = Path(__file__).resolve().parents[2] / "docs/contracts/direct-connection-create.schema.json"


class DirectConnectionConsumerTests(unittest.TestCase):
    def setUp(self):
        self.validator = Draft202012Validator(
            json.loads(SCHEMA.read_text(encoding="utf-8")), format_checker=FormatChecker()
        )
        self.request = {"name": "Trading", "baseUrl": "https://trading.example.test/api"}

    def test_http_api_connection_needs_no_module_manifest(self):
        self.assertEqual([], list(self.validator.iter_errors(self.request)))

    def test_tenant_credentials_and_executable_fields_are_rejected(self):
        for key, value in [("tenantId", "tenant-b"), ("secret", "example"),
                           ("script", "return true"), ("manifestUrl", "https://example.test/m")]:
            with self.subTest(key=key):
                request = copy.deepcopy(self.request)
                request[key] = value
                self.assertTrue(list(self.validator.iter_errors(request)))

    def test_requires_https_and_disallows_userinfo_query_and_fragment(self):
        for url in ["http://example.test", "https://u:p@example.test/api",
                    "https://example.test/api?key=x", "https://example.test/#fragment"]:
            with self.subTest(url=url):
                request = {**self.request, "baseUrl": url}
                self.assertTrue(list(self.validator.iter_errors(request)))

    def test_required_fields_and_name_limit(self):
        for request in [{"name": "Trading"}, {"baseUrl": "https://example.test"},
                        {**self.request, "name": ""}, {**self.request, "name": "x" * 129}]:
            with self.subTest(request=request):
                self.assertTrue(list(self.validator.iter_errors(request)))

    def test_name_cannot_contain_a_null_character(self):
        self.assertTrue(list(self.validator.iter_errors({**self.request, "name": "Tr\x00ading"})))

    def test_draft_operations(self):
        import yaml
        api = yaml.safe_load((SCHEMA.parent / "crm-api.openapi.yaml").read_text())
        path = "/api/v1/integrations/connections"
        for suffix, method, status in [("", "post", "201"), ("/{id}", "get", "200")]:
            operation = api["paths"][path + suffix][method]
            self.assertEqual(["DirectConnections"], operation.get("tags"))
            self.assertEqual(["integrations.install"], operation["x-required-scopes"])
            success = operation["responses"][status]
            self.assertIn("ETag", success["headers"])
            if method == "post":
                self.assertIn("Location", success["headers"])
            self.assertEqual("#/components/schemas/DirectConnection",
                             success["content"]["application/json"]["schema"]["$ref"])
