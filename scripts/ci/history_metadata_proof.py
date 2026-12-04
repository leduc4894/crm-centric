"""Narrow source proof only; caller-supplied expectations are not authorization.

This module is deliberately not connected to the security gate. A trusted host
must bind the exact native record, scanner and Git context to an approved review.
"""
from dataclasses import dataclass
import hashlib
import json
import re
from scripts.ci.finding_adjudication import finding_id


@dataclass(frozen=True)
class ProofContext:
    base: str
    candidate: str
    scanner: str
    configuration: str
    binary: str


@dataclass(frozen=True)
class ProofTarget:
    finding_id: str
    commit: str
    document_path: str
    document_blob: str
    contract_path: str
    contract_blob: str
    context: ProofContext


_ALLOWED = {
    'sdks/dotnet/Crm.Client/provenance.json': {'crm-api.openapi.yaml', 'direct-credential-write.schema.json'},
    'sdks/typescript/crm/provenance.json': {'crm-api.openapi.yaml', 'direct-credential-write.schema.json'},
    'sdks/dotnet/Platform.Operations.Client/provenance.json': {'platform-operations.openapi.yaml'},
    'sdks/typescript/operations/provenance.json': {'platform-operations.openapi.yaml'},
}
_HEX40 = re.compile(r'[0-9a-f]{40}\Z')
_HEX64 = re.compile(r'[0-9a-f]{64}\Z')


def _unique(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError('ambiguous JSON')
        result[key] = value
    return result


def _constant(_):
    raise ValueError('invalid JSON number')


def _blob_oid(data):
    return hashlib.sha1(b'blob ' + str(len(data)).encode('ascii') + b'\0' + data).hexdigest()


def verify_provenance(record, target, context, reader, occurrences):
    """Return whether source matches a narrow metadata proof, never approval.

    ``reader.in_range(commit, base, candidate)`` and ``reader.read_blob`` are
    supplied by a trusted host. The latter returns (Git blob OID, bytes, mode).
    This function does not authenticate the reader or an approval inventory.
    """
    try:
        if not isinstance(target, ProofTarget) or not isinstance(context, ProofContext) or context != target.context:
            return False
        if (not _HEX40.fullmatch(context.base) or not _HEX40.fullmatch(context.candidate)
                or context.scanner != '8.30.1' or not _HEX64.fullmatch(context.configuration)
                or not _HEX64.fullmatch(context.binary) or not _HEX40.fullmatch(target.commit)
                or not _HEX40.fullmatch(target.document_blob) or not _HEX40.fullmatch(target.contract_blob)
                or not _HEX64.fullmatch(target.finding_id) or type(occurrences) is not int or occurrences != 1):
            return False
        allowed = _ALLOWED.get(target.document_path, set())
        if not target.contract_path.startswith('docs/contracts/'):
            return False
        name = target.contract_path.removeprefix('docs/contracts/')
        if name not in allowed or target.contract_path != 'docs/contracts/' + name:
            return False
        if not isinstance(record, dict) or len(record) > 32:
            return False
        # Native scanner JSON cannot contain NaN/Infinity or unbounded records.
        encoded_record = json.dumps(record, sort_keys=True, separators=(',', ':'), allow_nan=False)
        if len(encoded_record.encode('utf-8')) > 65_536:
            return False
        if (finding_id(record) != target.finding_id
                or record.get('Commit') != target.commit or record.get('File') != target.document_path
                or record.get('RuleID') != 'generic-api-key' or record.get('Secret') != 'REDACTED'):
            return False
        line_no, end_line = record.get('StartLine'), record.get('EndLine')
        start, end = record.get('StartColumn'), record.get('EndColumn')
        if any(type(x) is not int for x in (line_no, end_line, start, end)) or line_no < 1 or line_no != end_line or start < 1 or end < start:
            return False
        if reader.in_range(target.commit, context.base, context.candidate) is not True:
            return False
        oid, document, mode = reader.read_blob(target.commit, target.document_path)
        contract_oid, contract, contract_mode = reader.read_blob(target.commit, target.contract_path)
        if (mode != '100644' or contract_mode != '100644' or not isinstance(document, bytes) or not isinstance(contract, bytes)
                or len(document) > 1_048_576 or len(contract) > 16_777_216 or oid != target.document_blob
                or contract_oid != target.contract_blob or _blob_oid(document) != oid or _blob_oid(contract) != contract_oid):
            return False
        text = document.decode('utf-8', 'strict')
        parsed = json.loads(text, object_pairs_hook=_unique, parse_constant=_constant)
        if not isinstance(parsed, dict) or not isinstance(parsed.get('inputHashes'), dict):
            return False
        value = parsed['inputHashes'].get(name)
        if not isinstance(value, str) or not _HEX64.fullmatch(value) or hashlib.sha256(contract).hexdigest() != value:
            return False
        # Git and Gitleaks count LF, not Unicode separator characters inside JSON.
        lines = text.split('\n')
        if line_no > len(lines):
            return False
        line = lines[line_no - 1]
        # Column bounds are a sanity check, not a claim about scanner offset semantics.
        if not line.isascii() or len(line) > 4096 or end > len(line.encode('ascii')) + 1:
            return False
        member = re.fullmatch(r'[ \t]*"' + re.escape(name) + r'"[ \t]*:[ \t]*"' + value + r'"[ \t]*,?[ \t]*\r?', line)
        if member is None or len(re.findall(r'"' + re.escape(name) + r'"[ \t]*:', text)) != 1:
            return False
        match = record.get('Match')
        expected = name + '": "REDACTED"'
        redacted = line.replace(value, 'REDACTED')
        return isinstance(match, str) and match == expected and match.count('REDACTED') == 1 and redacted.count(match) == 1
    except MemoryError:
        raise
    except Exception:
        # A diagnostic source-reader failure cannot become a proof.
        return False
