"""Independent module-side known-answer fixture and verifier model, not CRM runtime."""
import base64
import hmac


def sign_challenge(key, request):
    fields = ["crm-install-challenge-v1", "POST", "/.well-known/crm-installation-challenge",
              request["challengeId"], request["installationId"], request["manifestHash"],
              request["source"], request["nonce"], str(request["expiresAt"])]
    framed = ("\n".join(fields) + "\n").encode("ascii")
    return base64.urlsafe_b64encode(hmac.digest(key, framed, "sha256")).decode("ascii").rstrip("=")


def verify_challenge(key, response, now, expected_binding, consumed):
    if response["challengeId"] in consumed or now >= response["expiresAt"]:
        return False
    if any(response[field] != expected for field, expected in expected_binding.items()):
        return False
    if not hmac.compare_digest(sign_challenge(key, response), response["signature"]):
        return False
    consumed.add(response["challengeId"])
    return True
