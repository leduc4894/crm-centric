"""Example strict consumer parser; it is not the CRM HTTP implementation."""
import json


def _unique_object(pairs):
    result = {}
    for name, value in pairs:
        if name in result:
            raise ValueError("duplicate property")
        result[name] = value
    return result


def parse_object(payload):
    def reject_nonfinite(_):
        raise ValueError("non-finite numbers are not JSON")

    value = json.loads(payload, object_pairs_hook=_unique_object, parse_constant=reject_nonfinite)
    if not isinstance(value, dict):
        raise ValueError("object required")
    return value


def canonical_origin(value):
    """Reject noncanonical origin input; production egress must independently enforce policy."""
    import ipaddress
    import re
    from urllib.parse import urlsplit

    if not isinstance(value, str) or not value.isascii() or not value.startswith("https://"):
        raise ValueError("noncanonical origin")
    if any(ord(c) <= 32 or ord(c) == 127 or c in "\\@?#%" for c in value):
        raise ValueError("forbidden URI character")
    parsed = urlsplit(value)
    if parsed.scheme != "https" or not parsed.hostname or parsed.path or parsed.query or parsed.fragment:
        raise ValueError("origin authority only")
    host = parsed.hostname
    try:
        port = parsed.port
    except ValueError as error:
        raise ValueError("invalid port") from error
    if port is not None and (port < 1 or port == 443):
        raise ValueError("noncanonical port")
    if ":" in host:
        address = ipaddress.IPv6Address(host)
        if address.ipv4_mapped is not None:
            raise ValueError("mapped IPv6 literal")
        canonical_host = f"[{address.compressed}]"
    elif re.fullmatch(r"[0-9.]+", host):
        canonical_host = str(ipaddress.IPv4Address(host))
    else:
        if len(host) > 253 or host.endswith("."):
            raise ValueError("invalid DNS host")
        for label in host.split("."):
            if not re.fullmatch(r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?", label):
                raise ValueError("invalid DNS label")
            if label.startswith("xn--"):
                try:
                    if label.encode("ascii").decode("idna").encode("idna").decode("ascii") != label:
                        raise ValueError("noncanonical A-label")
                except UnicodeError as error:
                    raise ValueError("invalid A-label") from error
        canonical_host = host
    canonical = "https://" + canonical_host + (f":{port}" if port is not None else "")
    if value != canonical:
        raise ValueError("noncanonical representation")
    return canonical


def validate_action_binding(verified_snapshot, action_id, request_endpoint, granted_scopes):
    """Example receiver check; caller supplies an already authenticated snapshot and grants."""
    descriptor = verified_snapshot.get(action_id)
    return bool(descriptor and descriptor.get("endpoint") == request_endpoint and
                set(descriptor.get("requiredScopes", ())).issubset(set(granted_scopes)))


def manifest_identity(value):
    """Compute draft URL identity; .NET transport round-trip still requires runtime tests."""
    import re
    from urllib.parse import unquote_to_bytes, urlsplit

    if not isinstance(value, str) or not value.isascii() or any(ord(c) <= 32 or ord(c) == 127 for c in value):
        raise ValueError("invalid URL characters")
    if any(c in value for c in "\\@?#") or re.search(r"%(?![0-9a-fA-F]{2})", value):
        raise ValueError("ambiguous URL")
    parsed = urlsplit(value)
    if parsed.scheme.lower() != "https" or not parsed.hostname or "%" in parsed.netloc or parsed.netloc.endswith(":"):
        raise ValueError("invalid authority")
    try:
        port = parsed.port
    except ValueError as error:
        raise ValueError("invalid port") from error
    if port is not None and port < 1:
        raise ValueError("invalid port")
    host = parsed.hostname
    origin_host = f"[{host}]" if ":" in host else host
    origin = "https://" + origin_host + (f":{port}" if port is not None and port != 443 else "")
    canonical_origin(origin)
    path = parsed.path or "/"
    if not path.startswith("/") or any(unquote_to_bytes(part) in (b".", b"..") for part in path.split("/")):
        raise ValueError("ambiguous path")
    return origin + path


def schema_identity(value):
    """Keep signed schema URI/query unchanged; this does not make a network request."""
    import re

    if not isinstance(value, str) or not value.isascii() or "#" in value or "\\" in value:
        raise ValueError("invalid schema URI")
    if any(ord(c) <= 32 or ord(c) == 127 for c in value) or re.search(r"%(?![0-9a-fA-F]{2})", value):
        raise ValueError("invalid schema URI")
    location = value.split("?", 1)[0]
    if manifest_identity(location) != location:
        raise ValueError("noncanonical schema location")
    return value
