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

    def test_connection_list_contract_is_scoped_and_bounded(self):
        import yaml
        api = yaml.safe_load((SCHEMA.parent / "crm-api.openapi.yaml").read_text())
        op = api["paths"]["/api/v1/integrations/connections"]["get"]
        self.assertEqual(["DirectConnectionListing"], op["tags"])
        self.assertIn("omitted", op["description"])
        self.assertIn("not an authorization", op["description"])
        self.assertEqual(["integrations.install"], op["x-required-scopes"])
        params = {p.get("name"): p for p in op["parameters"] if "name" in p}
        self.assertEqual(100, params["limit"]["schema"]["maximum"])
        self.assertIn("cursor", params)
        self.assertEqual("#/components/schemas/DirectConnectionPage", op["responses"]["200"]["content"]["application/json"]["schema"]["$ref"])
        page = api["components"]["schemas"]["DirectConnectionPage"]
        self.assertFalse(page["additionalProperties"])
        self.assertEqual({"items", "nextCursor"}, set(page["properties"]))

    def test_packaged_list_consumer_uses_locked_normalized_dependencies(self):
        consumer = SCHEMA.parents[2] / "tests/ClientConsumers/dotnet-direct-list"
        script = (consumer / "run.sh").read_text()
        self.assertIn("packages.lock.json", script)
        self.assertIn("--locked-mode", script)
        self.assertIn("normalize_packages.py", script)


class DirectCredentialConsumerTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        import yaml
        cls.api = yaml.safe_load((SCHEMA.parent / "crm-api.openapi.yaml").read_text())

    def test_credential_operations_preserve_authorization_and_concurrency(self):
        base = "/api/v1/integrations/connections/{id}"
        operations = [("/credentials", "get", "200"),
                      ("/credentials/{slot}", "put", "202"),
                      ("/credentials/{slot}", "delete", "202"),
                      ("/credentials/{slot}/test", "post", "200"),
                      ("/credential-operations/{operationId}", "get", "200")]
        for suffix, method, status in operations:
            with self.subTest(suffix=suffix, method=method):
                operation = self.api["paths"][base + suffix][method]
                self.assertEqual(["DirectConnectionCredentials"], operation["tags"])
                self.assertEqual(["integrations.install"], operation["x-required-scopes"])
                self.assertIn(status, operation["responses"])
                self.assertEqual({"type": "string", "const": "no-store"},
                    operation["responses"][status]["headers"]["Cache-Control"]["schema"])
                if method in ("put", "delete"):
                    names = {p.get("name") for p in operation["parameters"] if "name" in p}
                    refs = {p.get("$ref") for p in operation["parameters"] if "$ref" in p}
                    self.assertIn("Idempotency-Key", names)
                    self.assertIn("#/components/parameters/IfMatch", refs)
                    for code in ("400", "401", "403", "404", "409", "412", "428", "503"):
                        self.assertEqual("#/components/responses/DirectCredentialProblem", operation["responses"][code]["$ref"])
                if suffix == "/credentials":
                    self.assertIn("ETag", operation["responses"][status]["headers"])
                if suffix.endswith("/test"):
                    self.assertIn("#/components/parameters/IfMatch",
                                  {p.get("$ref") for p in operation["parameters"]})

    def test_credential_write_has_bounded_write_only_secret(self):
        schema = json.loads((SCHEMA.parent / "direct-credential-write.schema.json").read_text())
        validator = Draft202012Validator(schema)
        self.assertTrue(all(x["properties"]["value"]["writeOnly"] for x in schema["oneOf"]))
        good = [{"slot": "outbound-api-key", "value": "example-key"},
                {"slot": "inbound-hmac", "value": "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="}]
        for request in good:
            self.assertEqual([], list(validator.iter_errors(request)))
        for request in [{"slot": "outbound-api-key", "value": "x" * 4097},
                        {"slot": "outbound-api-key", "value": "bad\nkey"},
                        {"slot": "inbound-hmac", "value": "AA=="},
                        {"slot": "inbound-hmac", "value": "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB="},
                        {"slot": "outbound-api-key", "value": "sample", "tenantId": "forged"},
                        {"slot": "other", "value": "sample"}]:
            with self.subTest(request=request):
                self.assertTrue(list(validator.iter_errors(request)))

    def test_credential_metadata_and_operation_forbid_secret_fields(self):
        definitions = self.api["components"]["schemas"]
        for name in ("DirectCredentialMetadata", "DirectCredentialOperation"):
            schema = definitions[name]
            self.assertFalse(schema["additionalProperties"])
            self.assertTrue({"value", "secret", "token", "secretRef"}.isdisjoint(schema["properties"]))
        self.assertEqual({"outbound-api-key", "inbound-hmac"},
            set(definitions["DirectCredentialMetadata"]["properties"]["slot"]["enum"]))

    def test_metadata_shapes_reject_secret_material(self):
        definitions = self.api["components"]["schemas"]
        metadata = Draft202012Validator(definitions["DirectCredentialMetadata"], format_checker=FormatChecker())
        operation = Draft202012Validator(definitions["DirectCredentialOperation"], format_checker=FormatChecker())
        sample = {"slot": "inbound-hmac", "version": 1, "status": "active", "keyId": "public-key-1"}
        op = {"id": "00000000-0000-4000-8000-000000000001", "status": "pending"}
        self.assertFalse(list(metadata.iter_errors(sample)))
        self.assertFalse(list(operation.iter_errors(op)))
        for key in ("value", "secret", "token", "secretRef"):
            with self.subTest(key=key):
                self.assertTrue(list(metadata.iter_errors({**sample, key: "synthetic"})))
                self.assertTrue(list(operation.iter_errors({**op, key: "synthetic"})))

    def test_route_and_secret_slot_must_agree(self):
        op = self.api["paths"]["/api/v1/integrations/connections/{id}/credentials/{slot}"]["put"]
        self.assertIn("must match the route slot", op["description"])

    def test_credential_errors_are_problem_and_no_store(self):
        response = self.api["components"]["responses"]["DirectCredentialProblem"]
        self.assertTrue(response["headers"]["Cache-Control"]["required"])
        self.assertEqual("no-store", response["headers"]["Cache-Control"]["schema"]["const"])
        self.assertEqual("#/components/schemas/Problem",
            response["content"]["application/problem+json"]["schema"]["$ref"])

    def test_failed_operation_requires_safe_reason_and_correlation(self):
        schema = self.api["components"]["schemas"]["DirectCredentialOperation"]
        validator = Draft202012Validator(schema, format_checker=FormatChecker())
        failed = {"id": "00000000-0000-4000-8000-000000000001", "status": "failed"}
        self.assertTrue(list(validator.iter_errors(failed)))
        self.assertFalse(list(validator.iter_errors({**failed, "reasonToken": "DIRECT_CREDENTIAL_FAILED", "correlationId": "00000000-0000-4000-8000-000000000002"})))

    def test_credential_values_reject_line_terminators(self):
        schema = json.loads((SCHEMA.parent / "direct-credential-write.schema.json").read_text())
        validator = Draft202012Validator(schema)
        valid_hmac = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="
        for slot, value in [("outbound-api-key", "example\n"),
                            ("outbound-api-key", "example\r"),
                            ("outbound-api-key", "example\r\n"),
                            ("outbound-api-key", "example\u007f"),
                            ("outbound-api-key", "example\u2028"),
                            ("inbound-hmac", valid_hmac + "\n"),
                            ("inbound-hmac", valid_hmac + "\r")]:
            with self.subTest(slot=slot, terminal=repr(value[-1])):
                self.assertTrue(list(validator.iter_errors({"slot": slot, "value": value})))
