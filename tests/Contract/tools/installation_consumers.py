"""Frozen old/new response consumers, independent from CRM runtime."""
from uuid import UUID

from jsonschema import Draft202012Validator, FormatChecker


def legacy_accepts(schema, value):
    return Draft202012Validator(schema, format_checker=FormatChecker()).is_valid(value)


def new_receipt_id(value):
    if not isinstance(value, dict) or set(value) != {"installationId", "status", "statusUrl", "correlationId"}:
        raise ValueError("unexpected receipt fields")
    identifier = value["installationId"]
    try:
        if str(UUID(identifier)) != identifier or str(UUID(value["correlationId"])) != value["correlationId"]:
            raise ValueError("noncanonical UUID")
    except (TypeError, AttributeError) as error:
        raise ValueError("invalid UUID") from error
    if value["status"] != "accepted" or value["statusUrl"] != "/api/v1/integrations/installations/" + identifier:
        raise ValueError("invalid acceptance receipt")
    return identifier


def new_installation_summary(value):
    """Independent display consumer for a verified installation response."""
    if not isinstance(value, dict) or 'lastHealthAt' not in value:
        raise ValueError('health observation is required')
    health = value['lastHealthAt']
    if health is not None and (not isinstance(health, str) or not FormatChecker().conforms(health, 'date-time')):
        raise ValueError('invalid health timestamp')
    if value.get('phase') in ('active', 'degraded'):
        if health is None or not isinstance(value.get('grantedScopes'), list):
            raise ValueError('completed health and active grants are required')
    return value.get('phase'), health
