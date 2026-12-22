#!/usr/bin/env python3
"""Generate the response-signing v1 (RFC 9421 profile) conformance vectors.

This is the only way to regenerate response-signing/v1/corpus.json and
response-signing/v1/manifest.json. It uses only the Python standard library.
The credentials and roots come from response-signing/chain/. The generator makes
no new keys and no new certificates. ECDSA uses RFC 6979 deterministic nonces
with low-S normalization, so a rerun writes identical bytes.

The generator never imports or calls a signer or verifier under test. Each
expected result is set here from response-signing/v1/PROFILE.md and
response-signing/v1/README.md. Run ci/verify-response-signing-v1-vectors.py to
check every expectation with a separate verifier.

Usage:
  python3 response-signing/generate-v1.py          # write the files
  python3 response-signing/generate-v1.py --check  # fail if a file differs
"""
import argparse
import base64
import copy
import hashlib
import json
from pathlib import Path
import sys
from urllib.parse import urlsplit

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import v1_certificates as pki  # noqa: E402
from v1_certificates import (  # noqa: E402
    CURVE_N, GENERATOR, children, ecdsa_verify, integer, point_multiply, rfc6979_nonce, sequence, timestamp)
DIRECTORY = HERE / "v1"
CHAIN = HERE / "chain"


PREFIX = "x-datadog-feature-flags-"
DIGEST = PREFIX + "content-digest"
CERTIFICATE = PREFIX + "signing-certificate"
SIGNING_CHAIN = PREFIX + "signing-chain"
MINIMUM_LEAF = PREFIX + "minimum-leaf-not-before"
IGNORED = "dd-flag-selection-ignored"
SKIPPED = PREFIX + "signing-skipped"
TAG = "datadog.feature-flags.precomputed-assignments.v1"
ALG = "ecdsa-p256-sha256"
LABEL = "feature-flags"
NOW = json.loads((CHAIN / "manifest.json").read_bytes())["now"]
SITE = json.loads((CHAIN / "manifest.json").read_bytes())["site"]

# Rule 2. Request components carry `;req`. The order is the signer order (README).
ALLOWED_REQUEST = ["@method", "@authority", "@path", "@query", "content-digest", "dd-client-token",
                   "authorization", "content-type", "dd-application-id", "dd-assignment-token",
                   "dd-service", "x-rkyv", "x-dd-feature-flags-capabilities"]
ALLOWED_RESPONSE = ["@status", "content-type", DIGEST, CERTIFICATE, SIGNING_CHAIN, MINIMUM_LEAF, IGNORED]
REQUEST_HEADERS = [name for name in ALLOWED_REQUEST if not name.startswith("@")]
ACT_ON = [MINIMUM_LEAF, IGNORED]
CAPABILITIES = "x-dd-feature-flags-capabilities"


def component(name, req=False, params=None):
    """One covered component: a name and its parameters as an ordered list."""
    return {"name": name, "params": params if params is not None else ([("req", True)] if req else [])}


# The Accept-Signature list of the synthetic SDK (PROFILE.md "Request").
REQUIRED = [component("@status"), component("content-type"), component(DIGEST), component(CERTIFICATE),
            component(SIGNING_CHAIN), component("@method", True), component("@authority", True),
            component("@path", True), component("@query", True), component("content-digest", True),
            component("dd-client-token", True)]

# SDK reason codes (README "Rule codes"). v1 chain codes keep their v1 mapping.
SDK_REASONS = {
    "accept-signature": "unsupported-request", "request-digest": "unsupported-request",
    "duplicate-request-header": "unsupported-request", "request-header-not-ascii": "unsupported-request",
    "combined-semantic-header": "unsupported-request", "request-shape": "unsupported-request",
    "response-too-large": "response-too-large", "response-status": "invalid-proof",
    "signature-input-syntax": "invalid-proof", "signature-syntax": "invalid-proof",
    "missing-proof": "missing-proof", "duplicate-proof": "invalid-proof",
    "component-not-allowed": "invalid-proof", "component-duplicate": "invalid-proof",
    "required-component-missing": "invalid-proof", "request-header-not-covered": "invalid-proof",
    "parameter-alg": "invalid-proof", "parameter-tag": "invalid-proof", "parameter-nonce": "invalid-proof",
    "parameter-keyid": "invalid-proof", "parameter-created": "invalid-proof",
    "parameter-expires": "invalid-proof", "parameter-unknown": "invalid-proof", "certificate-base64": "invalid-proof",
    "certificate-size": "invalid-proof", "chain-count": "invalid-proof", "chain-encoding": "invalid-proof",
    "covered-component-absent": "invalid-proof", "multiple-field-lines": "invalid-proof",
    "header-value-not-ascii": "invalid-proof", "combined-response-header": "invalid-proof",
    "minimum-leaf-not-before-syntax": "invalid-proof",
    "response-time": "expired-proof",
    "response-digest-syntax": "invalid-proof", "response-digest": "invalid-signature",
    "signature-length": "invalid-proof", "signature-encoding": "invalid-proof", "signature-high-s": "invalid-proof",
    "signature-mismatch": "invalid-signature",
    # v1 chain rules (rule 8).
    "certificate-time": "expired-proof", "certificate-encoding": "invalid-certificate",
    "chain-root": "invalid-certificate", "chain-link": "invalid-certificate",
    "intermediate-path-length": "invalid-certificate", "leaf-eku": "invalid-certificate",
    "root-eku": "invalid-certificate",
    **{code: "invalid-certificate" for code in [
        "chain-name", "leaf-basic-constraints", "intermediate-basic-constraints", "intermediate-eku",
        "key-identifier", "critical-extension", "unsupported-constraint", "leaf-lifetime", "name-constraints",
        "name-constraints-permitted", "leaf-san", "leaf-site-host", "certificate-serial"]},
}

# ---------------------------------------------------------------------------
# Credentials from response-signing/chain/.


def encode(value):
    return base64.b64encode(value).decode("ascii")


def sha256(value):
    return hashlib.sha256(value).digest()


def pem_der(name):
    lines = (CHAIN / name).read_text().strip().splitlines()
    return base64.b64decode("".join(lines[1:-1]))


class Credential:
    """One chain/ credential file: the leaf key, the leaf and the intermediates."""

    def __init__(self, name):
        self.name = name
        self.json = json.loads((CHAIN / name).read_bytes())
        self.leaf = base64.b64decode(self.json["certificate_der_base64"])
        self.chain = [base64.b64decode(item) for item in self.json["intermediates_der_base64"]]
        key = base64.b64decode(self.json["private_key_pkcs8_der_base64"])
        ec_private_key = children(key)[2][2:]
        self.secret = int.from_bytes(children(ec_private_key)[1][2:], "big")
        spki = children(children(self.leaf)[0])[6]
        self.public = children(spki)[1][3:]
        validity = children(children(self.leaf)[0])[4]
        self.not_before, self.not_after = (time_value(item) for item in children(validity))
        x, y = point_multiply(self.secret, GENERATOR)
        assert self.public == b"\x04" + x.to_bytes(32, "big") + y.to_bytes(32, "big"), name


class Material:
    """Built certificates (v1_certificates.py) in the shape of a Credential."""

    def __init__(self, leaf, chain, key=None):
        key = key or leaf.key
        self.leaf, self.chain = leaf.der, [node.der for node in chain]
        self.secret, self.public = key.secret, key.public
        self.not_before, self.not_after = leaf.not_before, leaf.not_after
        self.json = {"version": 1, "generation": "synthetic",
                     "private_key_pkcs8_der_base64": encode(key.pkcs8()),
                     "certificate_der_base64": encode(leaf.der),
                     "intermediates_der_base64": [encode(node.der) for node in chain]}


def time_value(tlv):
    text = tlv[2:].decode()
    if tlv[0] == 0x17:
        text = ("19" if int(text[:2]) >= 50 else "20") + text
    return timestamp(f"{text[:4]}-{text[4:6]}-{text[6:8]}T{text[8:10]}:{text[10:12]}:{text[12:14]}")


CREDENTIALS = {name: Credential(name) for name in [
    "one-intermediate.json", "two-intermediates.json", "rotated-lower-intermediate.json", "backup-root.json",
    "other-product.json", "codesigning-leaf.json", "server-auth-leaf.json", "request-host-leaf.json",
    "missing-upper-intermediate.json", "unrelated-root.json", "root-eku-chain.json"]}
ROOTS = {name: pem_der(name) for name in [
    "root-a.pem", "root-b.pem", "root-eku-none.pem", "root-eku-ffe.pem", "root-eku-any.pem",
    "root-eku-codesigning-ffe.pem", "root-eku-codesigning.pem", "root-eku-server-auth.pem", "root-pathlen-0.pem"]}


def raw_sign(secret, message, high_s=False):
    """ECDSA P-256 SHA-256 as raw r || s (RFC 9421 section 3.3.4)."""
    digest_bytes = sha256(message)
    e = int.from_bytes(digest_bytes, "big")
    nonce = rfc6979_nonce(secret, digest_bytes)
    r = point_multiply(nonce, GENERATOR)[0] % CURVE_N
    s = pow(nonce, -1, CURVE_N) * (e + r * secret) % CURVE_N
    if s > CURVE_N // 2:
        s = CURVE_N - s
    if high_s:
        s = CURVE_N - s
    return r.to_bytes(32, "big") + s.to_bytes(32, "big")


def unpadded(value):
    """Base64 of `value` without `=` padding (not canonical)."""
    return encode(value).rstrip("=")


def pad_bits(value):
    """Base64 of `value` with its lowest pad bit set (not canonical). It decodes to `value` leniently."""
    text = encode(value)
    assert text.endswith("=")
    alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"
    last = len(text.rstrip("=")) - 1
    changed = text[:last] + alphabet[alphabet.index(text[last]) ^ 1] + text[last + 1:]
    assert base64.b64decode(changed) == value and changed != text
    return changed


def raw_verify(public, message, signature):
    r, s = int.from_bytes(signature[:32], "big"), int.from_bytes(signature[32:], "big")
    return len(signature) == 64 and ecdsa_verify(public, message, sequence(integer(r), integer(s)))


# ---------------------------------------------------------------------------
# RFC 8941 serialization (section 4.1) of the values that this profile uses.

def sf_string(value):
    return '"' + value.replace("\\", "\\\\").replace('"', '\\"') + '"'


def sf_bare(value):
    if value is True:
        return "?1"
    if value is False:
        return "?0"
    if isinstance(value, int):
        return str(value)
    if isinstance(value, bytes):
        return ":" + encode(value) + ":"
    if isinstance(value, Token):
        return str(value)
    return sf_string(value)


class Token(str):
    """An RFC 8941 token, serialized without quotes."""


def sf_params(params):
    return "".join(f";{key}" if value is True else f";{key}={sf_bare(value)}" for key, value in params)


def deduplicated(params):
    """RFC 8941 parsing: a repeated key keeps its first position and its last value."""
    result = {}
    for key, value in params:
        result[key] = value
    return list(result.items())


def identifier(item):
    return sf_string(item["name"]) + sf_params(item["params"])


def inner_list(components, params):
    return "(" + " ".join(identifier(item) for item in components) + ")" + sf_params(params)


# ---------------------------------------------------------------------------
# Requests, responses and the signature base.

REQUEST_BODY = b'{"subject":{"id":"synthetic-user","country":"US"},"dd_env":"production"}'
SELECTION_REQUEST_BODY = (b'{"data":{"type":"precompute-assignments-request","attributes":{'
                          b'"subject":{"id":"synthetic-user","country":"US"},"dd_env":"production",'
                          b'"flag_selection":{"tags":["team:payments"],"key_patterns":null}}}}')
RESPONSE_BODY = (b'{"flags":{"critical-demo":{"variation":"off","value":false}},'
                 b'"rulesRevision":"synthetic-r1","label":"caf\xc3\xa9"}')
GZIP_RESPONSE_BODY = ("H4sIAAAAAAACAyXMwQnDMAxG4V3+c3Lo1WN0A9WVEoFqg+UYgvFAnaOLxSXXj8frEKPNETpi0aqRbH3zJ/+hUVGqmhMC"
                      "sgiWKXYwgpA5j7GgHMb+5KZ+V36muvO8rOUxc6MX2+RI8vtiXPbTAXRsAAAA")
BASE_URL = "https://flags.example.test:443/precompute/assignments?dd_env=production&marker=a%2Fb"


# The fixed nonce seed of the corpus. Another seed changes every signature.
NONCE_SEED = bytes.fromhex("763173206e6f6e63652f")


def nonce_for(case_id):
    return hashlib.sha256(NONCE_SEED + case_id.encode()).hexdigest()[:32]


def digest_value(body):
    return "sha-256=:" + encode(sha256(body)) + ":"


def accept_signature(nonce, components=None, tag=TAG, alg=ALG):
    params = [("nonce", nonce), ("tag", tag), ("alg", alg)]
    return LABEL + "=" + inner_list(REQUIRED if components is None else components, params)


DEFAULT_HEADERS = [["content-type", "application/json"], ["dd-client-token", "synthetic-client-token"],
                   ["dd-application-id", "synthetic-app"], ["x-use-cache", "true"],
                   [CAPABILITIES, "synthetic-capability-a,synthetic-capability-b"]]


def make_request(case_id, url=BASE_URL, headers=None, body=REQUEST_BODY, nonce=None, digest_body=None):
    """The request that the SDK sends: its headers, Accept-Signature and Content-Digest."""
    headers = copy.deepcopy(DEFAULT_HEADERS if headers is None else headers)
    headers += [["accept-signature", accept_signature(nonce or nonce_for(case_id))],
                ["content-digest", digest_value(body if digest_body is None else digest_body)]]
    return {"method": "POST", "url": url, "headers": headers, "body_base64": encode(body)}


def field_values(headers, name):
    return [value for key, value in headers if key.lower() == name]


def message_value(request, response, item):
    """The RFC 9421 component value, or None when the component is absent."""
    name = item["name"]
    from_request = ("req", True) in item["params"]
    if name == "@status":
        return str(response["status"])
    if name.startswith("@"):
        url = urlsplit(request["url"])
        host = url.hostname.lower()
        authority = f"[{host}]" if ":" in host else host
        if url.port is not None and url.port != {"https": 443, "http": 80}[url.scheme]:
            authority += f":{url.port}"
        return {"@method": request["method"], "@authority": authority, "@path": url.path or "/",
                "@query": "?" + url.query, "@target-uri": request["url"],
                "@scheme": url.scheme}.get(name, "")
    found = field_values((request if from_request else response)["headers"], name)
    if not found:
        return None
    return ", ".join(value.strip(" \t") for value in found)


def allowed(item):
    if item["params"] == [("req", True)]:
        return item["name"] in ALLOWED_REQUEST
    return not item["params"] and item["name"] in ALLOWED_RESPONSE


def signature_base(request, response, components, member):
    lines = []
    for item in components:
        value = message_value(request, response, item)
        if value is None:
            # Only a component outside the allowed set can be absent here. The
            # verifier rejects it (rule 2) before it builds a base.
            assert not allowed(item), item
            value = ""
        lines.append(f"{identifier(item)}: {value}")
    lines.append(f'"@signature-params": {member}')
    return "\n".join(lines)


def accept_signature_components(request):
    """The components that the request Accept-Signature member `feature-flags` lists (generated input only)."""
    value = field_values(request["headers"], "accept-signature")[0]
    inside = value[value.index("(") + 1:value.index(")")]
    result = []
    for text in inside.split(" "):
        name, _, rest = text[1:].partition('"')
        result.append(component(name, rest == ";req"))
    return result


def signer_components(request, response_headers):
    """README "Signer rules": the components that the reference signer covers."""
    components = accept_signature_components(request)
    listed = {(item["name"], bool(item["params"])) for item in components}
    for name in REQUEST_HEADERS:
        if (name, True) not in listed and field_values(request["headers"], name):
            components.append(component(name, True))
    for name in ACT_ON:
        if (name, False) not in listed and field_values(response_headers, name):
            components.append(component(name))
    return components


def response_case(case_id, group, accept, reason, description, *, v1_case=None, credential="one-intermediate.json",
                  anchor="root-a.pem", now=NOW, request=None, edge_request=None, created=None, expires=None,
                  response_extra=(), components=None, params=None, input_lines=None, signature_lines=None,
                  high_s=False, digest_body=None, wire=False, mutate=None, leaf_der=None, spec_reading=None,
                  base_lines=None, content_type="application/json", material=None, anchor_der=None):
    """Build one response that the edge signs, then apply `mutate` after signing.

    `request` is the SDK's own copy. `edge_request` is what the edge received when
    a MITM changed the request in flight. `params` maps the default parameter list
    to the signed list. `input_lines` and `signature_lines` map the canonical
    header values to the field lines that the response carries. `material` and
    `anchor_der` replace the chain/ credential and root with built certificates.
    """
    cred = material or CREDENTIALS[credential]
    request = request or make_request(case_id)
    edge = edge_request or request
    created = now if created is None else created
    expires = min(created + 300, cred.not_after) if expires is None else expires
    leaf = cred.leaf if leaf_der is None else leaf_der
    headers = [["content-type", content_type], ["cache-control", "no-store, no-transform"],
               *[list(pair) for pair in response_extra],
               [DIGEST, digest_value(RESPONSE_BODY if digest_body is None else digest_body)],
               [CERTIFICATE, encode(leaf)], [SIGNING_CHAIN, ",".join(encode(item) for item in cred.chain)]]
    response = {"status": 200, "headers": headers, "body_base64": encode(RESPONSE_BODY)}
    covered = signer_components(edge, headers) if components is None else components(signer_components(edge, headers))
    nonce = accept_signature_nonce(edge)
    signed_params = [("created", created), ("expires", expires), ("nonce", nonce),
                     ("keyid", sha256(leaf).hex()), ("alg", ALG), ("tag", TAG)]
    if params is not None:
        signed_params = params(signed_params)
    member = inner_list(covered, signed_params)
    base = signature_base(edge, response, covered, inner_list(covered, deduplicated(signed_params)))
    if base_lines is not None:
        base = "\n".join(base_lines(base.split("\n")))
    signature = raw_sign(cred.secret, base.encode(), high_s)
    assert raw_verify(cred.public, base.encode(), signature)
    inputs = [f"{LABEL}={member}"] if input_lines is None else input_lines(member)
    signatures = [f"{LABEL}=:{encode(signature)}:"] if signature_lines is None else signature_lines(signature)
    headers += [["signature-input", value] for value in inputs] + [["signature", value] for value in signatures]
    if wire:
        headers.append(["content-encoding", "gzip"])
        response["wire_body_base64"] = GZIP_RESPONSE_BODY
    case = {"id": case_id, "group": group, "v1_case": v1_case, "description": description,
            "credential": credential, "anchor": anchor, "now": now, "site": SITE, "request": request,
            "response": response,
            "expected_accept": accept, "rejection_reason": reason}
    if not accept:
        case["sdk_reason"] = SDK_REASONS[reason]
    if material is not None:
        case["credential"] = None
    if anchor_der is not None:
        case["anchor"] = None
        case["anchor_der_base64"] = encode(anchor_der)
    elif anchor != "root-a.pem":
        case["anchor_der_base64"] = encode(ROOTS[anchor])
    if mutate is not None:
        mutate(case)
    if accept:
        case["signature_base"] = base
        case["verified_response_headers"] = {
            item["name"]: (field_values(case["response"]["headers"], item["name"]) or [None])[0]
            for item in covered if item["name"] in ACT_ON and not item["params"]}
    if spec_reading is not None:
        case["spec_reading"] = spec_reading
    return case


PROOF_HEADERS = ["signature-input", "signature", DIGEST, CERTIFICATE, SIGNING_CHAIN]


def repeated_lines(case):
    """PROFILE.md rule 6 (1238228): the rule code is informative for these cases.

    A repeated field line in the request or the response, a comma in an allowed
    request header (an iOS URLRequest joins request lines with ","), or a comma in
    a proof header (HTTPURLResponse and fetch join response lines with ", "). The
    chain header separates its entries with ",", so only ", " counts there.
    """
    for message in (case["request"], case["response"]):
        names = [key.lower() for key, _ in message["headers"]]
        if len(names) != len(set(names)):
            return True
    for key, value in case["request"]["headers"]:
        if key.lower() in REQUEST_HEADERS and key.lower() != CAPABILITIES and "," in value:
            return True
    return any(key.lower() in PROOF_HEADERS and (", " if key.lower() == SIGNING_CHAIN else ",") in value
               for key, value in case["response"]["headers"])


def accept_signature_nonce(request):
    value = field_values(request["headers"], "accept-signature")[0]
    return value.split(';nonce="')[1].split('"')[0]


# ---------------------------------------------------------------------------
# Changes after signing.

def set_response(name, value):
    """Change, add (when absent) or remove (value None) one response header."""
    def transform(case):
        headers = case["response"]["headers"]
        names = [key.lower() for key, _ in headers]
        if value is None:
            case["response"]["headers"] = [pair for pair in headers if pair[0].lower() != name]
        elif name in names:
            headers[names.index(name)][1] = value
        else:
            headers.insert(2, [name, value])
    return transform


def append_response(name, value):
    def transform(case):
        case["response"]["headers"].append([name, value])
    return transform


def set_request(name, value):
    """Change, add or remove (value None) one header of a request copy."""
    def transform(request):
        headers = request["headers"]
        names = [key.lower() for key, _ in headers]
        if value is None:
            request["headers"] = [pair for pair in headers if pair[0].lower() != name]
        elif name in names:
            headers[names.index(name)][1] = value
        else:
            headers.insert(len(headers) - 2, [name, value])
        return request
    return transform


def with_headers(case_id, extra, **options):
    return make_request(case_id, headers=DEFAULT_HEADERS + extra, **options)


def drop(*names):
    """Remove covered components (by name and request flag) from the signer list."""
    def transform(components):
        return [item for item in components if (item["name"], bool(item["params"])) not in names]
    return transform


def add_components(*items):
    def transform(components):
        return components + list(items)
    return transform


def replace_param(key, value):
    def transform(params):
        if value is None:
            return [(k, v) for k, v in params if k != key]
        return [(k, value if k == key else v) for k, v in params]
    return transform


def signature_value(transform):
    """A Signature header with the raw signature changed by `transform`."""
    return lambda signature: [f"{LABEL}=:{encode(transform(signature))}:"]


# Signature bytes for labels that the verifier ignores or rejects before it verifies.
FILLER_A, FILLER_B = b"\x01" * 64, b"\x02" * 64


def scalars(r, s):
    return r.to_bytes(32, "big") + s.to_bytes(32, "big")


# ---------------------------------------------------------------------------
# Cases.

def ported(cases):
    """Custom-transcript design cases that still apply to v1, with the v1 name where possible."""
    add = cases.append
    one, two = CREDENTIALS["one-intermediate.json"], CREDENTIALS["two-intermediates.json"]

    # Accepted controls.
    add(response_case("valid-current", "ported", True, None, "One intermediate under root A.",
                      v1_case="valid-current"))
    add(response_case("valid-two-intermediates", "ported", True, None, "Two intermediates under root A.",
                      v1_case="valid-two-intermediates", credential="two-intermediates.json"))
    add(response_case("valid-rotated-lower-intermediate-no-history", "ported", True, None,
                      "A rotated lower intermediate under the same upper intermediate.",
                      v1_case="valid-rotated-lower-intermediate-no-history",
                      credential="rotated-lower-intermediate.json"))
    add(response_case("valid-backup-root", "ported", True, None, "Two intermediates under the backup root B.",
                      credential="backup-root.json", anchor="root-b.pem"))
    for root, case_id in [("root-eku-none.pem", "valid-root-eku-none"), ("root-eku-any.pem", "valid-root-eku-any"),
                          ("root-eku-codesigning-ffe.pem", "valid-root-eku-codesigning-ffe")]:
        add(response_case(case_id, "ported", True, None, f"The root-eku-chain credential under {root}.",
                          v1_case=case_id if case_id == "valid-root-eku-any" else None,
                          credential="root-eku-chain.json", anchor=root))
    add(response_case("root-eku-codesigning", "ported", True, None,
                      "The root-eku-chain credential under root-eku-codesigning.pem. An issuer EKU with codeSigning "
                      "is accepted.", v1_case="root-eku-codesigning", credential="root-eku-chain.json",
                      anchor="root-eku-codesigning.pem"))
    headers = [["content-type", "application/json"], [CAPABILITIES, "synthetic-capability-a"],
               ["dd-client-token", "synthetic-overridden-token"],
               ["authorization", "Bearer synthetic-opaque-value"], ["dd-application-id", ""]]
    authorized_request = make_request("valid-effective-token-and-authorization", headers=headers)
    authorized = response_case("valid-effective-token-and-authorization", "ported", True, None,
                               "An overridden token, `authorization`, and an empty `dd-application-id`. "
                               "The signer covers each one with `;req`.",
                               v1_case="valid-effective-token-and-authorization", request=authorized_request)
    add(authorized)
    add(response_case("valid-gzip-application-bytes", "ported", True, None,
                      "gzip transport bytes. The content digest is over the decoded bytes.",
                      v1_case="valid-gzip-application-bytes", wire=True))
    headers = [["content-type", "application/json"], ["dd-client-token", "synthetic-client-token"]]
    add(response_case("valid-ipv6-and-absent-optional-headers", "ported", True, None,
                      "An IPv6 host with a port that is not the default, and no optional request headers.",
                      v1_case="valid-ipv6-and-absent-optional-headers",
                      request=make_request("valid-ipv6-and-absent-optional-headers",
                                           url="https://[2001:db8::1]:8443/precompute/assignments",
                                           headers=headers)))
    add(response_case("valid-empty-query", "ported", True, None,
                      "The URL ends in `?` with no query. `@query` is `?`.", v1_case="valid-empty-query",
                      request=make_request("valid-empty-query",
                                           "https://flags.example.test:443/precompute/assignments?")))
    add(response_case("valid-no-query", "ported", True, None,
                      "The URL has no `?`. `@query` is `?`, the same as an empty query. v1 signed an empty value.",
                      request=make_request("valid-no-query", "https://flags.example.test/precompute/assignments")))
    add(response_case("valid-uppercase-host", "ported", True, None,
                      "The URL host is in uppercase. `@authority` is lowercase.",
                      request=make_request("valid-uppercase-host",
                                           "https://FLAGS.Example.TEST/precompute/assignments?dd_env=production")))
    mixed = response_case("valid-mixed-case-header-names", "ported", True, None,
                          "Request and response header names in mixed case. Component names stay lowercase.",
                          v1_case="valid-mixed-case-header-names")
    for message in (mixed["request"], mixed["response"]):
        message["headers"] = [["-".join(part[:1].upper() + part[1:] for part in name.split("-")), value]
                              for name, value in message["headers"]]
    add(mixed)
    add(response_case("valid-x-rkyv-present", "ported", True, None, "The SDK sends `x-rkyv`. It is covered.",
                      v1_case="valid-x-rkyv-present",
                      request=with_headers("valid-x-rkyv-present", [["x-rkyv", "true"]])))
    gate = with_headers("valid-gate-and-telemetry-headers", [
        ["dd-assignment-token", "synthetic-assignment-token"], ["dd-service", "synthetic-service"],
        ["traceparent", "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"]])
    add(response_case("valid-gate-and-telemetry-headers", "ported", True, None,
                      "`dd-assignment-token` and `dd-service` are covered (rule 3). `traceparent` is not in the "
                      "allowed set and is not covered.",
                      v1_case="valid-unlisted-gate-and-telemetry-headers", request=gate))
    add(response_case("valid-unlisted-staging-header", "ported", True, None,
                      "The request has `x-use-cache`, and the signature does not cover it. `x-use-cache` is "
                      "deliberately unbound (PROFILE.md \"Request\"), so the verifier accepts.",
                      v1_case="valid-unlisted-staging-header"))

    # Time rules (rule 9), with created and expires in place of issued-at and expires-at.
    for case_id, created, accept in [("valid-issued-at-30-seconds-ahead", NOW + 30, True),
                                     ("valid-issued-at-1-second-ahead", NOW + 1, True),
                                     ("valid-proof-aged-299-seconds", NOW - 299, True),
                                     ("future-issued-at", NOW + 31, False),
                                     ("expired-response", NOW - 300, False)]:
        add(response_case(case_id, "ported", accept, None if accept else "response-time",
                          f"`created` is now {created - NOW:+d} seconds.", v1_case=case_id, created=created))
    add(response_case("excess-response-lifetime", "ported", False, "response-time",
                      "`expires - created` is 301.", v1_case="excess-response-lifetime", expires=NOW + 301))
    add(response_case("issued-at-equals-expires-at", "ported", False, "response-time", "`created` equals `expires`.",
                      v1_case="issued-at-equals-expires-at", created=NOW + 1, expires=NOW + 1))
    add(response_case("expired-leaf", "ported", False, "certificate-time", "`now` is after the leaf `not_after`.",
                      v1_case="expired-leaf", now=one.not_after + 10, expires=one.not_after + 310))
    # The intermediate and the root start 2 and 4 seconds before the leaf. Use a time
    # inside both windows, so that only the leaf window fails.
    chain_start = max(time_value(children(children(children(der)[0])[4])[0])
                      for der in one.chain + [ROOTS["root-a.pem"]])
    assert chain_start <= one.not_before - 1
    add(response_case("future-leaf", "ported", False, "certificate-time",
                      "`now` is 1 second before the leaf `not_before`, and inside the intermediate and root windows.",
                      v1_case="future-leaf", now=one.not_before - 1))
    add(response_case("leaf-not-before-after-issued-at", "ported", False, "certificate-time",
                      "`created` is 1 second before the leaf `not_before`, and inside the intermediate and root "
                      "windows.", v1_case="leaf-not-before-after-issued-at",
                      now=one.not_before + 20, created=one.not_before - 1))
    for remaining in [300, 1]:
        add(response_case(f"leaf-expires-in-{remaining}-seconds", "ported", True, None,
                          f"The leaf has {remaining} seconds left. `expires` is the leaf `not_after`.",
                          v1_case=f"leaf-expires-in-{remaining}-seconds", now=one.not_after - remaining))
    add(response_case("proof-outlives-leaf-by-one-second", "ported", False, "certificate-time",
                      "`expires` is one second after the leaf `not_after`.",
                      v1_case="proof-outlives-leaf-by-one-second", now=one.not_after - 299,
                      expires=one.not_after + 1))
    add(response_case("at-leaf-and-proof-expiry", "ported", False, "response-time",
                      "`now` equals `expires` and the leaf `not_after`.", v1_case="at-leaf-and-proof-expiry",
                      now=one.not_after, created=one.not_after - 1, expires=one.not_after))

    # Chain rules (rule 8).
    # libdd-rc does not check the EKU or the path length of the pinned root.
    for case_id, credential, anchor, reason, v1_name in [
        ("leaf-eku-other-product-only", "other-product.json", "root-a.pem", "leaf-eku", "leaf-eku-other-product-only"),
        ("leaf-wrong-eku", "server-auth-leaf.json", "root-a.pem", "leaf-eku", "leaf-wrong-eku"),
        ("leaf-san-request-host", "request-host-leaf.json", "root-a.pem", "leaf-site-host", None),
        ("missing-middle-intermediate", "missing-upper-intermediate.json", "root-a.pem", "key-identifier",
         "missing-middle-intermediate"),
        ("unrelated-root", "unrelated-root.json", "root-a.pem", "key-identifier", "unrelated-root"),
        ("root-eku-server-auth", "root-eku-chain.json", "root-eku-server-auth.pem", None, None),
        ("root-eku-ffe-only", "root-eku-chain.json", "root-eku-ffe.pem", None, "valid-root-eku-ffe"),
        ("root-pathlen-zero", "root-eku-chain.json", "root-pathlen-0.pem", None, "root-pathlen-zero"),
        ("two-intermediates-under-backup-root-pinned-a", "backup-root.json", "root-a.pem", "key-identifier", None),
    ]:
        add(response_case(case_id, "ported", reason is None, reason, f"The {credential} credential under {anchor}.",
                          v1_case=v1_name, credential=credential, anchor=anchor))
    lower, upper = (encode(item) for item in two.chain)

    # libdd-rc builds the path by AKI from the sent certificates, so their order and
    # repeated or unused entries do not matter. The edge signs the header as sent.
    add(resigned(response_case, "reversed-chain-order", None, f"{upper},{lower}", "reversed-chain-order",
                 "The chain header has the intermediates in reverse order. libdd-rc builds the path by AKI."))
    add(resigned(response_case, "four-intermediates", None, f"{lower},{upper},{upper},{upper}", "four-intermediates",
                 "The chain header repeats the upper intermediate: four entries, one path."))
    # The edge signs the chain header as sent, so only the chain rule fails.
    for case_id, value, reason, v1_name in [
        ("seven-intermediates", ",".join([lower] + [upper] * 6), "chain-count", None),
        ("chain-empty-entry", f"{lower},,{upper}", "chain-encoding", "chain-empty-entry"),
        ("chain-trailing-comma", f"{lower},{upper},", "chain-encoding", "chain-trailing-comma"),
        ("chain-space-after-comma", f"{lower}, {upper}", "chain-encoding", "chain-space-after-comma"),
        ("chain-entry-not-base64", f"{lower},not@base64", "chain-encoding", "chain-entry-not-base64"),
        ("chain-entry-oversized", f"{lower},{'A' * 5464}", "certificate-size", "chain-entry-oversized"),
    ]:
        add(resigned(response_case, case_id, reason, value, v1_name))
    add(response_case("legacy-intermediate-header-only", "ported", False, "missing-proof",
                      "The chain is in the removed `x-datadog-feature-flags-signing-intermediate` header.",
                      v1_case="legacy-intermediate-header-only", credential="two-intermediates.json",
                      mutate=rename_chain_header))
    add(response_case("missing-intermediate", "ported", False, "missing-proof", "The chain header is absent.",
                      v1_case="missing-intermediate", mutate=set_response(SIGNING_CHAIN, None)))
    add(response_case("duplicate-chain-header", "ported", False, "duplicate-proof",
                      "A second chain header field line.", v1_case="duplicate-chain-header",
                      credential="two-intermediates.json", mutate=append_response(SIGNING_CHAIN, f"{lower},{upper}")))
    add(response_case("oversized-certificate", "ported", False, "certificate-size",
                      "The leaf header holds 4097 bytes.", v1_case="oversized-certificate",
                      leaf_der=b"\x00" * 4097))
    add(response_case("malformed-certificate-base64", "ported", False, "certificate-base64",
                      "The leaf header is not base64.", v1_case="malformed-certificate-base64",
                      mutate=set_response(CERTIFICATE, "not@base64")))
    add(response_case("certificate-trailing-der", "ported", False, "certificate-encoding",
                      "The leaf DER has one extra byte. `keyid` is the SHA-256 of these bytes.",
                      v1_case="certificate-trailing-der", leaf_der=one.leaf + b"\x00"))
    add(response_case("certificate-id-mismatch", "ported", False, "parameter-keyid",
                      "`keyid` is the SHA-256 of a different leaf.", v1_case="certificate-id-mismatch",
                      params=replace_param("keyid", sha256(two.leaf).hex())))
    add(response_case("certificate-id-uppercase", "ported", False, "parameter-keyid",
                      "`keyid` is in uppercase hex.", v1_case="certificate-id-uppercase",
                      params=replace_param("keyid", sha256(one.leaf).hex().upper())))
    add(response_case("v1-proof-headers-only", "ported", False, "missing-proof",
                      "The response has only v1 proof headers and no `Signature-Input` (downgrade).",
                      v1_case="valid-current", mutate=v1_headers_only))

    # One request field changed in flight. The edge signed its view; the SDK binds its own copy.
    base_request = make_request("changed-request")
    for case_id, change, v1_name in [
        ("changed-request-path", lambda r: dict(r, url=BASE_URL.replace("/assignments", "/other")), "changed-request-path"),
        ("changed-authority", lambda r: dict(r, url=BASE_URL.replace("flags.", "other.")), "changed-authority"),
        ("changed-query-order", lambda r: dict(r, url=BASE_URL.replace(
            "dd_env=production&marker=a%2Fb", "marker=a%2Fb&dd_env=production")), "changed-query-order"),
        ("changed-effective-token", set_request("dd-client-token", "different-token"), "changed-effective-token"),
        ("changed-content-type", set_request("content-type", "text/plain"), "changed-content-type"),
        ("changed-application-id", set_request("dd-application-id", "synthetic-other-app"), "changed-application-id"),
        ("changed-capabilities", set_request(CAPABILITIES, "synthetic-capability-a"), "changed-capabilities"),
        ("changed-request-body", lambda r: dict(r, body_base64=encode(REQUEST_BODY + b" "), headers=set_request(
            "content-digest", digest_value(REQUEST_BODY + b" "))(copy.deepcopy(r))["headers"]), "changed-request-body"),
    ]:
        request = copy.deepcopy(base_request)
        edge = change(copy.deepcopy(base_request))
        add(response_case(case_id, "ported", False, "signature-mismatch",
                          "A MITM changed one request field. The edge signed the changed request.",
                          v1_case=v1_name, request=request, edge_request=edge))
    rkyv = with_headers("changed-x-rkyv", [["x-rkyv", "true"]])
    add(response_case("changed-x-rkyv", "ported", False, "signature-mismatch", "A MITM changed `x-rkyv`.",
                      v1_case="changed-x-rkyv", request=rkyv, edge_request=set_request("x-rkyv", "false")(
                          copy.deepcopy(rkyv))))
    add(response_case("changed-authorization", "ported", False, "signature-mismatch",
                      "A MITM changed `authorization`.", v1_case="changed-authorization",
                      request=authorized_request, edge_request=set_request(
                          "authorization", "Bearer synthetic-other-value")(copy.deepcopy(authorized_request))))
    add(response_case("changed-nonce", "ported", False, "parameter-nonce",
                      "The edge signed a different nonce.", v1_case="changed-nonce",
                      edge_request=make_request("changed-nonce", nonce="0" * 32)))
    add(response_case("added-x-rkyv", "ported", False, "request-header-not-covered",
                      "The SDK sent `x-rkyv`. The response does not cover it (rule 3).", v1_case="added-x-rkyv",
                      request=with_headers("added-x-rkyv", [["x-rkyv", "true"]]),
                      edge_request=make_request("added-x-rkyv")))
    add(response_case("listed-request-header-removed-in-transit", "ported", False, "request-header-not-covered",
                      "A proxy removed `x-rkyv`. The edge did not get it and did not cover it.",
                      v1_case="listed-request-header-removed-in-transit",
                      request=with_headers("listed-request-header-removed-in-transit", [["x-rkyv", "true"]]),
                      edge_request=make_request("listed-request-header-removed-in-transit")))
    add(response_case("duplicate-request-semantic-header", "ported", False, "duplicate-request-header",
                      "The SDK request has two `dd-application-id` field lines.",
                      v1_case="duplicate-request-semantic-header",
                      request=with_headers("duplicate-request-semantic-header", [["dd-application-id", "synthetic-app"]])))
    add(response_case("comma-in-single-value-header", "ported", False, "combined-semantic-header",
                      "The SDK `content-type` contains a comma (rule 5).", v1_case="comma-in-single-value-header",
                      request=make_request("comma-in-single-value-header", headers=[
                          ["content-type", "application/json,text/plain"]] + DEFAULT_HEADERS[1:])))

    # Response fields changed after signing.
    add(response_case("changed-response-bytes", "ported", False, "response-digest",
                      "The body changed after signing. The digest header did not.", v1_case="changed-response-bytes",
                      mutate=lambda c: c["response"].update(body_base64=encode(RESPONSE_BODY + b" "))))
    add(response_case("changed-http-status", "ported", False, "response-status", "The status changed to 201.",
                      v1_case="changed-http-status", mutate=lambda c: c["response"].update(status=201)))
    add(response_case("changed-listed-content-type", "ported", False, "signature-mismatch",
                      "The covered response `content-type` changed after signing.",
                      v1_case="changed-listed-content-type", mutate=set_response("content-type", "text/plain")))
    add(response_case("cryptographic-signature-tampering", "ported", False, "signature-mismatch",
                      "s + 1.", v1_case="cryptographic-signature-tampering",
                      signature_lines=signature_value(lambda sig: sig[:32] + (int.from_bytes(sig[32:], "big") + 1)
                                                      .to_bytes(32, "big"))))
    for version in ["v2", "v3"]:
        add(response_case(f"tag-{version}", "ported", False, "parameter-tag",
                          f"`tag` ends in `.{version}`, not `.v1`.",
                          v1_case="draft-v3-domain" if version == "v3" else "unsupported-prototype-version-2",
                          params=replace_param("tag", TAG[:-2] + version)))

    # Flag selection (rules 3 and 4).
    selection = make_request("valid-flag-selection-ignored-present", body=SELECTION_REQUEST_BODY)
    present = response_case("valid-flag-selection-ignored-present", "ported", True, None,
                            "The edge sends `dd-flag-selection-ignored` and covers it. The SDK acts on it.",
                            v1_case="valid-flag-selection-ignored-present", request=selection,
                            response_extra=[[IGNORED, "invalid_tag"]])
    add(present)
    add(response_case("valid-flag-selection-ignored-absent", "ported", True, None,
                      "A request with a selection. The edge sends no `dd-flag-selection-ignored`.",
                      v1_case="valid-flag-selection-ignored-absent",
                      request=make_request("valid-flag-selection-ignored-absent", body=SELECTION_REQUEST_BODY)))
    add(response_case("removed-flag-selection-ignored", "ported", False, "covered-component-absent",
                      "A MITM removed the covered `dd-flag-selection-ignored`.",
                      v1_case="removed-flag-selection-ignored", request=selection,
                      response_extra=[[IGNORED, "invalid_tag"]], mutate=set_response(IGNORED, None)))
    add(response_case("changed-flag-selection-ignored", "ported", False, "signature-mismatch",
                      "A MITM changed the covered `dd-flag-selection-ignored`.",
                      v1_case="changed-flag-selection-ignored", request=selection,
                      response_extra=[[IGNORED, "invalid_tag"]], mutate=set_response(IGNORED, "too_many_values")))
    add(response_case("added-flag-selection-ignored", "ported", True, None,
                      "A MITM added `dd-flag-selection-ignored`. It is not covered, so the SDK does not act on it.",
                      v1_case="added-flag-selection-ignored",
                      request=make_request("added-flag-selection-ignored", body=SELECTION_REQUEST_BODY),
                      mutate=set_response(IGNORED, "invalid_tag")))


def resigned(build, case_id, reason, chain_value, v1_name,
             description="The chain header is malformed. The edge signed it as sent."):
    """A two-intermediate response whose signed chain header is `chain_value`. `reason` None is an accept."""
    case = build(case_id, "ported", reason is None, reason, description,
                 v1_case=v1_name, credential="two-intermediates.json",
                 mutate=None)
    # Sign again over the malformed value, so that only the chain rule fails.
    cred = CREDENTIALS["two-intermediates.json"]
    headers = case["response"]["headers"]
    for pair in headers:
        if pair[0] == SIGNING_CHAIN:
            pair[1] = chain_value
    member = field_values(headers, "signature-input")[0][len(LABEL) + 1:]
    covered = signer_components(case["request"], headers)
    base = signature_base(case["request"], case["response"], covered, member)
    signature = raw_sign(cred.secret, base.encode())
    for pair in headers:
        if pair[0] == "signature":
            pair[1] = f"{LABEL}=:{encode(signature)}:"
    if "signature_base" in case:
        case["signature_base"] = base
    return case


def rename_chain_header(case):
    for pair in case["response"]["headers"]:
        if pair[0] == SIGNING_CHAIN:
            pair[0] = PREFIX + "signing-intermediate"


def v1_headers_only(case):
    headers = [pair for pair in case["response"]["headers"] if pair[0] not in ("signature-input", "signature")]
    headers += [[PREFIX + "signature-version", "1"], [PREFIX + "issued-at", str(case["now"])],
                [PREFIX + "expires-at", str(case["now"] + 300)],
                [PREFIX + "certificate-id", sha256(CREDENTIALS["one-intermediate.json"].leaf).hex()],
                [PREFIX + "signature", "MEUCIQ" + "A" * 90]]
    case["response"]["headers"] = headers


def components_cases(cases):
    """Rules 1 to 4: the allowed set, the required set, and the bound headers."""
    add = cases.append
    for case_id, item in [
        ("component-not-allowed-response-cache-control", component("cache-control")),
        ("component-not-allowed-request-traceparent", component("traceparent", True)),
        ("component-not-allowed-target-uri", component("@target-uri", True)),
        ("component-not-allowed-method-without-req", component("@method")),
        ("component-not-allowed-status-with-req", component("@status", True)),
        ("component-not-allowed-response-content-digest", component("content-digest")),
        ("component-not-allowed-request-signing-certificate", component(CERTIFICATE, True)),
    ]:
        request = make_request(case_id, headers=DEFAULT_HEADERS + (
            [["traceparent", "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"]]
            if item["name"] == "traceparent" else []))
        extra = [["content-digest", digest_value(RESPONSE_BODY)]] if item["name"] == "content-digest" and \
            not item["params"] else []
        add(response_case(case_id, "components", False, "component-not-allowed",
                          f"The signature covers {identifier(item)}, which is outside the allowed set (rule 2).",
                          request=request, response_extra=extra, components=add_components(item)))
    future = with_headers("listed-unknown-request-header", [["x-synthetic-future", "synthetic-value"]])
    add(response_case("listed-unknown-request-header", "components", False, "component-not-allowed",
                      "The signature covers an unknown request header. The custom-transcript design allowed this; v1 rule 2 does not.",
                      v1_case="valid-listed-unknown-request-header", request=future,
                      components=add_components(component("x-synthetic-future", True))))
    add(response_case("component-duplicate", "components", False, "component-duplicate",
                      "`dd-client-token;req` occurs twice.",
                      components=add_components(component("dd-client-token", True))))
    for case_id, name, req in [("required-component-missing-client-token", "dd-client-token", True),
                               ("required-component-missing-query", "@query", True),
                               ("required-component-missing-chain", SIGNING_CHAIN, False),
                               ("required-component-missing-content-digest", DIGEST, False),
                               ("required-component-missing-status", "@status", False)]:
        add(response_case(case_id, "components", False, "required-component-missing",
                          f"The signature does not cover `{name}`, which `Accept-Signature` lists (rule 1).",
                          components=drop((name, req))))
    gate = [["dd-assignment-token", "synthetic-assignment-token"], ["dd-service", "synthetic-service"]]
    for name in ["dd-assignment-token", "dd-service", "dd-application-id", "content-type", CAPABILITIES]:
        case_id = f"request-header-not-covered-{name}"
        add(response_case(case_id, "components", False, "request-header-not-covered",
                          f"The SDK sent `{name}`. The response does not cover it (rule 3).",
                          request=with_headers(case_id, gate), components=drop((name, True))))
    add(response_case("request-header-not-covered-authorization", "components", False, "request-header-not-covered",
                      "The SDK sent `authorization`. The response does not cover it (rule 3).",
                      request=with_headers("request-header-not-covered-authorization",
                                           [["authorization", "Bearer synthetic-opaque-value"]]),
                      components=drop(("authorization", True))))
    add(response_case("covered-request-header-added-in-transit", "components", False, "covered-component-absent",
                      "A MITM added `dd-service`. The edge covered it. The SDK did not send it.",
                      edge_request=with_headers("covered-request-header-added-in-transit-edge",
                                                [["dd-service", "synthetic-service"]],
                                                nonce=nonce_for("covered-request-header-added-in-transit"))))
    add(response_case("valid-components-in-other-order", "components", True, None,
                      "The covered components are in an order that differs from `Accept-Signature` (rule 1).",
                      components=lambda items: list(reversed(items))))
    selection = make_request("selection-ignored-not-covered", body=SELECTION_REQUEST_BODY)
    add(response_case("selection-ignored-not-covered", "components", True, None,
                      "`dd-flag-selection-ignored` is present and not covered. The SDK accepts the response and "
                      "does not act on the header (rule 4).", v1_case="selection-ignored-not-listed",
                      request=selection, response_extra=[[IGNORED, "invalid_tag"]], components=drop((IGNORED, False))))
    add(response_case("minimum-leaf-not-before-not-covered", "components", True, None,
                      "`x-datadog-feature-flags-minimum-leaf-not-before` is present and not covered. The SDK does "
                      "not act on it (rule 4).", response_extra=[[MINIMUM_LEAF, str(NOW - 3600)]],
                      components=drop((MINIMUM_LEAF, False))))
    add(response_case("valid-minimum-leaf-not-before-covered", "components", True, None,
                      "The edge covers `x-datadog-feature-flags-minimum-leaf-not-before`. The SDK acts on it.",
                      response_extra=[[MINIMUM_LEAF, str(NOW - 3600)]]))
    add(response_case("valid-both-act-on-headers-covered", "components", True, None,
                      "The edge covers both act-on headers.",
                      request=make_request("valid-both-act-on-headers-covered", body=SELECTION_REQUEST_BODY),
                      response_extra=[[IGNORED, "invalid_tag"], [MINIMUM_LEAF, str(NOW - 3600)]]))


def parameter_cases(cases):
    """Rule 6."""
    add = cases.append
    one = CREDENTIALS["one-intermediate.json"]
    for key, value, text in [
        ("alg", "ecdsa-p384-sha384", "another algorithm"), ("alg", None, "absent"),
        ("alg", Token(ALG), "a token, not a string"),
        ("tag", None, "absent"), ("tag", "datadog.feature-flags.flagging.v2", "another product"),
        ("nonce", None, "absent"), ("nonce", "0" * 32, "another nonce"),
        ("keyid", None, "absent"), ("keyid", sha256(one.leaf).hex()[:63], "63 hex digits"),
        ("created", None, "absent"), ("created", str(NOW), "a string"), ("created", -1, "negative"),
        ("expires", None, "absent"), ("expires", str(NOW + 300), "a string"),
    ]:
        case_id = f"parameter-{key}-" + text.split(",")[0].replace(" ", "-")
        add(response_case(case_id, "parameters", False, f"parameter-{key}", f"`{key}` is {text}.",
                          params=replace_param(key, value)))
    nonce = nonce_for("parameter-nonce-uppercase")
    add(response_case("parameter-nonce-uppercase", "parameters", False, "parameter-nonce",
                      "`nonce` is the sent nonce in uppercase.", params=replace_param("nonce", nonce.upper())))
    add(response_case("parameter-unknown", "parameters", False, "parameter-unknown",
                      "The signature has an extra parameter that rule 6 does not name. Rule 6 rejects it.",
                      params=lambda params: params + [("synthetic", "value")]))
    add(response_case("valid-req-explicit-true", "parameters", True, None,
                      "Request components carry `;req=?1`. It parses to the same value as `;req` (rule 6), so the "
                      "base has `;req`.",
                      input_lines=lambda member: ["feature-flags=" + member.replace(";req", ";req=?1")]))
    add(response_case("signature-member-parameter", "parameters", False, "signature-syntax",
                      "The `Signature` member has a parameter. Rule 6 allows none.",
                      signature_lines=lambda sig: [f'feature-flags=:{encode(sig)}:;alg="{ALG}"']))


def label_cases(cases):
    """Rule 7."""
    add = cases.append
    other_input = 'sig1=("@status");created=1;keyid="synthetic"'
    other_signature = "sig1=:" + encode(b"\x01" * 64) + ":"
    add(response_case("other-label-only", "labels", False, "missing-proof",
                      "`Signature-Input` and `Signature` have only the label `sig1`.",
                      input_lines=lambda member: [other_input], signature_lines=lambda sig: [other_signature]))
    add(response_case("signature-input-other-label-only", "labels", False, "missing-proof",
                      "`Signature-Input` has only `sig1`. `Signature` has `feature-flags`.",
                      input_lines=lambda member: [other_input]))
    add(response_case("signature-other-label-only", "labels", False, "missing-proof",
                      "`Signature-Input` has `feature-flags`. `Signature` has only `sig1`.",
                      signature_lines=lambda sig: [other_signature]))
    add(response_case("valid-other-label-ignored", "labels", True, None,
                      "Each header has `feature-flags` and another label `sig1`. The verifier ignores `sig1`.",
                      input_lines=lambda member: [f"{other_input}, feature-flags={member}"],
                      signature_lines=lambda sig: [f"{other_signature}, feature-flags=:{encode(sig)}:"]))
    add(response_case("valid-other-label-on-second-line", "labels", True, None,
                      "Each header has a second field line with only `sig1`.",
                      input_lines=lambda member: [f"feature-flags={member}", other_input],
                      signature_lines=lambda sig: [f"feature-flags=:{encode(sig)}:", other_signature]))
    # PROFILE.md "Skip reason": the SDK never trusts the skip header.
    add(response_case("valid-signing-skipped-header-ignored", "labels", True, None,
                      f"A valid proof and an uncovered `{SKIPPED}` header. The SDK ignores the header.",
                      response_extra=[[SKIPPED, "request_digest_mismatch"]]))

    def unsigned_with_skip(case):
        set_response("signature-input", None)(case)
        set_response("signature", None)(case)
        case["response"]["headers"].append([SKIPPED, "request_digest_mismatch"])
    add(response_case("unsigned-with-signing-skipped-header", "labels", False, "missing-proof",
                      f"No `Signature-Input` or `Signature`, and `{SKIPPED}: request_digest_mismatch`. A required "
                      "SDK rejects it as a missing proof.", mutate=unsigned_with_skip))
    early =lambda member: member.replace(f"created={NOW}", f"created={NOW - 5}")
    add(response_case("two-ffe-labels-one-line", "labels", False, "duplicate-proof",
                      "`Signature-Input` has `feature-flags` twice on one line. The second member is the signed one, so a "
                      "parser that keeps the last value would accept.",
                      input_lines=lambda member: [f"feature-flags={early(member)}, feature-flags={member}"]))
    add(response_case("two-ffe-labels-two-lines", "labels", False, "duplicate-proof",
                      "`Signature-Input` has `feature-flags` on two field lines. The second one is the signed one.",
                      input_lines=lambda member: [f"feature-flags={early(member)}", f"feature-flags={member}"]))
    add(response_case("two-ffe-signatures", "labels", False, "duplicate-proof",
                      "`Signature` has `feature-flags` twice. The second value is the valid one.",
                      signature_lines=lambda sig: [f"feature-flags=:{encode(FILLER_B)}:, feature-flags=:{encode(sig)}:"]))
    add(response_case("duplicate-signature-input-line", "labels", False, "duplicate-proof",
                      "The same `Signature-Input` field line occurs twice.", v1_case="duplicate-proof-header",
                      input_lines=lambda member: [f"feature-flags={member}", f"feature-flags={member}"]))
    add(response_case("comma-combined-signature", "labels", False, "duplicate-proof",
                      "One `Signature` field line holds the same `feature-flags` member twice.",
                      v1_case="comma-combined-proof-header",
                      signature_lines=lambda sig: [f"feature-flags=:{encode(sig)}:, feature-flags=:{encode(sig)}:"]))


def signature_byte_cases(cases):
    """Rule 11 and the ECDSA scalar range."""
    add = cases.append
    n = CURVE_N
    for case_id, transform, reason, text in [
        ("signature-63-bytes", lambda sig: sig[:63], "signature-length", "The signature has 63 bytes."),
        ("signature-65-bytes", lambda sig: sig + b"\x00", "signature-length",
         "The signature has 65 bytes (one trailing byte)."),
        ("signature-72-bytes", lambda sig: sig + b"\x00" * 8, "signature-length", "The signature has 72 bytes."),
        ("signature-empty", lambda sig: b"", "signature-length", "The signature byte sequence is empty."),
        ("signature-der-in-place-of-raw", lambda sig: sequence(integer(int.from_bytes(sig[:32], "big")),
                                                                  integer(int.from_bytes(sig[32:], "big"))),
         "signature-length", "The signature is the DER form of the valid signature."),
        ("signature-r-zero", lambda sig: scalars(0, int.from_bytes(sig[32:], "big")), "signature-encoding", "r is 0."),
        ("signature-s-zero", lambda sig: scalars(int.from_bytes(sig[:32], "big"), 0), "signature-encoding", "s is 0."),
        ("signature-r-equals-n", lambda sig: scalars(n, int.from_bytes(sig[32:], "big")), "signature-encoding",
         "r is n."),
        ("signature-s-equals-n", lambda sig: scalars(int.from_bytes(sig[:32], "big"), n), "signature-encoding",
         "s is n."),
        ("signature-s-all-ones", lambda sig: scalars(int.from_bytes(sig[:32], "big"), 2 ** 256 - 1),
         "signature-encoding", "s is 2^256 - 1."),
        ("signature-bit-flip", lambda sig: sig[:10] + bytes([sig[10] ^ 1]) + sig[11:], "signature-mismatch",
         "One bit of r changed."),
    ]:
        add(response_case(case_id, "signature-bytes", False, reason, text, signature_lines=signature_value(transform)))
    add(response_case("signature-not-byte-sequence", "signature-bytes", False, "signature-syntax",
                      "The `Signature` member is a string, not a byte sequence.",
                      signature_lines=lambda sig: [f'feature-flags="{encode(sig)}"']))
    add(response_case("signature-bad-base64", "signature-bytes", False, "signature-syntax",
                      "The `Signature` byte sequence has a character outside base64.",
                      signature_lines=lambda sig: [f"feature-flags=:{encode(sig)[:-4]}!!!=:"]))
    # Byte Sequences must be canonical base64 with padding (red-team F4). A lenient
    # decoder gets the valid signature from both values.
    add(response_case("signature-unpadded", "signature-bytes", False, "signature-syntax",
                      "The valid `Signature` byte sequence without its `==` padding.",
                      signature_lines=lambda sig: [f"feature-flags=:{unpadded(sig)}:"]))
    add(response_case("signature-nonzero-pad-bits", "signature-bytes", False, "signature-syntax",
                      "The valid `Signature` byte sequence with a pad bit set in the last base64 character.",
                      signature_lines=lambda sig: [f"feature-flags=:{pad_bits(sig)}:"]))
    # Low-s (red-team F5): the signer emits s <= n / 2, and the verifier rejects a high-s
    # signature that is otherwise valid.
    high_s = response_case("signature-high-s", "signature-bytes", False, "signature-high-s",
                           "A valid signature with s greater than n / 2 (the other form of the same signature).",
                           v1_case="valid-high-s-signature", high_s=True)
    raw = base64.b64decode(field_values(high_s["response"]["headers"], "signature")[0][4:-1])
    assert int.from_bytes(raw[32:], "big") > CURVE_N // 2
    add(high_s)


def digest_cases(cases):
    add = cases.append
    add(response_case("response-digest-mismatch", "digests", False, "response-digest",
                      "The edge signed a digest header that does not match the decoded body.",
                      digest_body=RESPONSE_BODY + b"x"))
    add(response_case("response-digest-of-wire-bytes", "digests", False, "response-digest",
                      "The digest is over the gzip bytes, not the decoded bytes.", wire=True,
                      digest_body=base64.b64decode(GZIP_RESPONSE_BODY)))
    add(response_case("response-digest-missing", "digests", False, "missing-proof",
                      "The digest header is absent.", mutate=set_response(DIGEST, None)))
    add(response_case("response-digest-duplicate", "digests", False, "duplicate-proof",
                      "The digest header has two field lines.",
                      mutate=append_response(DIGEST, digest_value(RESPONSE_BODY))))
    for case_id, value, text in [
        ("response-digest-sha512-only", "sha-512=:" + encode(hashlib.sha512(RESPONSE_BODY).digest()) + ":",
         "The digest header has only `sha-512`."),
        ("response-digest-hex", "sha-256=" + sha256(RESPONSE_BODY).hex(), "The digest is a token of hex digits."),
        ("response-digest-two-members", digest_value(RESPONSE_BODY) + ", sha-512=:" +
         encode(hashlib.sha512(RESPONSE_BODY).digest()) + ":", "The digest header has `sha-256` and `sha-512`."),
        ("response-digest-short", "sha-256=:" + encode(sha256(RESPONSE_BODY)[:31]) + ":",
         "The digest byte sequence has 31 bytes."),
        ("response-digest-unpadded", "sha-256=:" + unpadded(sha256(RESPONSE_BODY)) + ":",
         "The correct digest without its `=` padding."),
        ("response-digest-nonzero-pad-bits", "sha-256=:" + pad_bits(sha256(RESPONSE_BODY)) + ":",
         "The correct digest with a pad bit set in the last base64 character."),
        ("response-digest-parameter", digest_value(RESPONSE_BODY) + ";a=1",
         "The correct digest with a parameter on the `sha-256` member."),
    ]:
        add(resign_digest(case_id, value, text))
    partial = REQUIRED[:-1]
    add(response_case("accept-signature-partial-list", "components", False, "accept-signature",
                      "The SDK's `Accept-Signature` omits `dd-client-token;req`. Rule 1 fixes the required set, so "
                      "the SDK rejects its own configuration. The edge covered the full set.",
                      request=set_request("accept-signature", accept_signature(
                          nonce_for("accept-signature-partial-list"), partial))(
                          make_request("accept-signature-partial-list"))))
    short = [item for item in REQUIRED if item["name"] != DIGEST]
    add(response_case("short-list-without-response-digest", "components", False, "accept-signature",
                      "The SDK configuration sends an `Accept-Signature` without "
                      "`x-datadog-feature-flags-content-digest`. The edge covers only that short list. The "
                      "verifier checks the fixed profile list (rule 1) and rejects.",
                      request=set_request("accept-signature", accept_signature(
                          nonce_for("short-list-without-response-digest"), short))(
                          make_request("short-list-without-response-digest"))))
    extra = with_headers("accept-signature-extra-component", [["dd-service", "synthetic-service"]])
    add(response_case("accept-signature-extra-component", "components", False, "accept-signature",
                      "The SDK lists `dd-service;req` in `Accept-Signature`. The list must be exactly the required "
                      "set. The edge covered it.",
                      request=set_request("accept-signature", accept_signature(
                          nonce_for("accept-signature-extra-component"),
                          REQUIRED + [component("dd-service", True)]))(extra)))
    add(response_case("accept-signature-extra-parameter", "components", False, "accept-signature",
                      "The SDK `Accept-Signature` has a `created` parameter. Only `nonce`, `tag` and `alg` are "
                      "allowed.",
                      request=set_request("accept-signature", accept_signature(
                          nonce_for("accept-signature-extra-parameter")) + ";created=1")(
                          make_request("accept-signature-extra-parameter"))))
    add(response_case("request-digest-mismatch", "digests", False, "request-digest",
                      "The SDK's own `Content-Digest` does not match its request body.",
                      request=make_request("request-digest-mismatch", digest_body=REQUEST_BODY + b" ")))
    add(response_case("request-digest-missing", "digests", False, "request-digest",
                      "The SDK request has no `Content-Digest`.",
                      request=set_request("content-digest", None)(make_request("request-digest-missing")),
                      components=drop(("content-digest", True)), edge_request=make_request("request-digest-missing")))


def resign_digest(case_id, value, text):
    """A response whose signed digest header is `value`, so only the digest syntax rule fails.

    A value with a comma fails the rule 5 comma check (step 7) before the digest syntax (step 10).
    """
    reason = "combined-response-header" if "," in value else "response-digest-syntax"
    case = response_case(case_id, "digests", False, reason, text)
    cred = CREDENTIALS["one-intermediate.json"]
    headers = case["response"]["headers"]
    for pair in headers:
        if pair[0] == DIGEST:
            pair[1] = value
    member = field_values(headers, "signature-input")[0][len(LABEL) + 1:]
    base = signature_base(case["request"], case["response"], signer_components(case["request"], headers), member)
    for pair in headers:
        if pair[0] == "signature":
            pair[1] = f"{LABEL}=:{encode(raw_sign(cred.secret, base.encode()))}:"
    return case


def structured_field_cases(cases):
    """RFC 8941 edge cases in Signature-Input."""
    add = cases.append

    def spaced(member):
        inside, params = member[1:].split(")", 1)
        return [" feature-flags=(  " + "   ".join(inside.split(" ")) + "  )" + params.replace(";", "; ")]
    add(response_case("valid-signature-input-extra-whitespace", "structured-fields", True, None,
                      "`Signature-Input` has extra spaces where RFC 8941 allows them: before the member, inside the "
                      "inner list, and after each `;`.", input_lines=spaced))
    add(response_case("valid-signature-input-other-member-whitespace", "structured-fields", True, None,
                      "Spaces and a tab around the comma between two members.",
                      input_lines=lambda member: [f'sig1=("@status");created=1 ,\t feature-flags={member}'],
                      signature_lines=lambda sig: [f"sig1=:{encode(FILLER_A)}:, feature-flags=:{encode(sig)}:"]))
    for case_id, transform, text in [
        ("signature-input-space-before-parameter", lambda m: m.replace(";created", " ;created"),
         "A space before `;created`. RFC 8941 does not allow it."),
        ("signature-input-tab-in-inner-list", lambda m: m.replace('" "', '"\t"', 1),
         "A tab between two inner-list items. RFC 8941 allows only spaces."),
        ("signature-input-uppercase-parameter", lambda m: m.replace(";created=", ";Created="),
         "The parameter name `Created` is in uppercase. RFC 8941 keys are lowercase."),
        ("signature-input-uppercase-label", None, "The label is `FFE`. RFC 8941 keys are lowercase."),
        ("signature-input-token-item", lambda m: m.replace('"@status"', "@status"),
         "An inner-list item is a token, not a string."),
        ("signature-input-not-inner-list", lambda m: '"@status"' + m[m.index(")") + 1:],
         "The member is a string, not an inner list."),
        ("signature-input-unterminated-string", lambda m: m.replace('"@status"', '"@status'),
         "A component string is not closed."),
        ("signature-input-duplicate-item-parameter", lambda m: m.replace('"@method";req', '"@method";req;req'),
         "`;req` occurs twice on `@method`."),
    ]:
        if transform is None:
            lines = lambda member: [f"FFE={member}"]
        else:
            lines = lambda member, t=transform: [f"feature-flags={t(member)}"]
        add(response_case(case_id, "structured-fields", False, "signature-input-syntax", text, input_lines=lines))
    add(response_case("signature-input-duplicate-parameter", "structured-fields", False, "signature-input-syntax",
                      "`created` occurs twice with different values. The signature covers the last value, so a "
                      "parser that keeps the last value would accept.",
                      params=lambda params: [("created", NOW - 5)] + params))
    for case_id, item, text in [
        ("inner-list-parameter-sf", component("content-type", params=[("sf", True)]), "`;sf` on `content-type`."),
        ("inner-list-parameter-bs", component("dd-client-token", params=[("req", True), ("bs", True)]),
         "`;bs` on `dd-client-token;req`."),
        ("inner-list-parameter-req-false", component("dd-client-token", params=[("req", False)]),
         "`;req=?0` on `dd-client-token`."),
        ("inner-list-parameter-name", component("@query-param", params=[("req", True), ("name", "dd_env")]),
         '`"@query-param";req;name="dd_env"`.'),
        ("inner-list-parameter-key", component(CERTIFICATE, params=[("key", "a")]),
         "`;key` on the certificate header."),
    ]:
        add(response_case(case_id, "structured-fields", False, "component-not-allowed",
                          f"An inner-list item has a parameter other than the bare `;req`: {text}",
                          components=add_components(item)))


def value_cases(cases):
    """Rule 5."""
    add = cases.append
    add(response_case("multiple-field-lines-content-type", "values", False, "multiple-field-lines",
                      "The covered response `content-type` has two field lines.",
                      mutate=append_response("content-type", "application/json")))
    selection = make_request("multiple-field-lines-flag-selection-ignored", body=SELECTION_REQUEST_BODY)
    add(response_case("multiple-field-lines-flag-selection-ignored", "values", False, "multiple-field-lines",
                      "The covered `dd-flag-selection-ignored` has two field lines.", request=selection,
                      response_extra=[[IGNORED, "invalid_tag"]], mutate=append_response(IGNORED, "invalid_tag")))
    sent = with_headers("repeated-capabilities-request-lines", [[CAPABILITIES, "synthetic-capability-c"]])
    edge = set_request(CAPABILITIES, None)(copy.deepcopy(sent))
    set_request(CAPABILITIES, ", ".join(field_values(sent["headers"], CAPABILITIES)))(edge)
    case = response_case("repeated-capabilities-request-lines", "values", False, "duplicate-request-header",
                         "The SDK request has two `x-dd-feature-flags-capabilities` lines. A proxy joined them with "
                         "\", \", and the edge signed that value. A stack that sees two lines rejects with "
                         "`duplicate-request-header`. A stack that joins them with \",\" builds another value, and "
                         "the signature fails. Both are rejects.", request=sent, edge_request=edge)
    case["platform_dependent"] = True
    add(case)
    add(response_case("multiple-field-lines-request-dd-service", "values", False, "duplicate-request-header",
                      "The SDK request has two `dd-service` field lines.",
                      request=with_headers("multiple-field-lines-request-dd-service",
                                           [["dd-service", "a"], ["dd-service", "b"]])))
    add(response_case("joined-content-type-field-lines", "values", False, "combined-response-header",
                      "The covered `content-type` is one value of two field lines joined with \", \", as browser "
                      "`fetch` and iOS `HTTPURLResponse` show it (rule 5).",
                      mutate=set_response("content-type", "application/json, application/json")))
    add(response_case("comma-in-response-content-type", "values", False, "combined-response-header",
                      "The edge signed a covered `content-type` that contains a comma (rule 5).",
                      content_type="application/json,text/plain"))
    add(response_case("comma-in-flag-selection-ignored", "values", False, "combined-response-header",
                      "The edge signed a covered `dd-flag-selection-ignored` that contains a comma (rule 5).",
                      request=make_request("comma-in-flag-selection-ignored", body=SELECTION_REQUEST_BODY),
                      response_extra=[[IGNORED, "invalid_tag,too_many_values"]]))
    add(response_case("non-ascii-response-content-type", "values", False, "header-value-not-ascii",
                      "The covered response `content-type` has a character outside printable ASCII.",
                      mutate=set_response("content-type", "application/json; x=café")))
    add(response_case("tab-in-response-content-type", "values", False, "header-value-not-ascii",
                      "The covered response `content-type` has a tab inside the value.",
                      mutate=set_response("content-type", "application/json;\tcharset=utf-8")))
    add(response_case("non-ascii-request-dd-service", "values", False, "request-header-not-ascii",
                      "The SDK `dd-service` has a character outside printable ASCII.",
                      request=with_headers("non-ascii-request-dd-service", [["dd-service", "café"]])))
    add(response_case("comma-in-request-dd-service", "values", False, "combined-semantic-header",
                      "The SDK `dd-service` contains a comma (rule 5).",
                      request=with_headers("comma-in-request-dd-service", [["dd-service", "a,b"]])))
    add(response_case("valid-capabilities-with-comma", "values", True, None,
                      "`x-dd-feature-flags-capabilities` contains a comma. Rule 5 allows it.",
                      request=with_headers("valid-capabilities-with-comma", [])))
    add(response_case("valid-trimmed-header-value", "values", True, None,
                      "The response `content-type` has a leading and a trailing space. The base has the trimmed value.",
                      mutate=set_response("content-type", " application/json ")))
    add(response_case("query-signed-as-empty-string", "values", False, "signature-mismatch",
                      "The URL has no `?`. The edge signed `@query` as an empty value (the v1 rule), not `?`.",
                      request=make_request("query-signed-as-empty-string",
                                           "https://flags.example.test/precompute/assignments"),
                      base_lines=lambda lines: [line[:-1] if line.startswith('"@query";req: ') else line
                                                for line in lines]))


def request_cases(cases):
    """Step 1: the shape of the SDK's own request (README `request-shape`)."""
    add = cases.append
    get = make_request("request-shape-get")
    get["method"] = "GET"
    add(response_case("request-shape-get", "request", False, "request-shape",
                      "The SDK's own request is a GET. Only a POST can carry a v1 proof.", request=get))
    for case_id, url, text in [
        ("request-shape-http", "http://flags.example.test/precompute/assignments?dd_env=production",
         "The SDK's own request URL is `http`, not `https`."),
        ("request-shape-user-info", "https://user@flags.example.test/precompute/assignments?dd_env=production",
         "The SDK's own request URL has user info."),
        ("request-shape-fragment", "https://flags.example.test/precompute/assignments?dd_env=production#part",
         "The SDK's own request URL has a fragment."),
    ]:
        add(response_case(case_id, "request", False, "request-shape", text, request=make_request(case_id, url)))


def proof_value_cases(cases):
    """Step 3 (empty proof headers) and step 7 (the leaf floor format)."""
    add = cases.append
    for case_id, name in [("empty-signing-certificate", CERTIFICATE), ("empty-signing-chain", SIGNING_CHAIN),
                          ("empty-response-digest", DIGEST)]:
        add(response_case(case_id, "values", False, "missing-proof",
                          f"`{name}` has one field line with an empty value. An empty proof header is absent.",
                          mutate=set_response(name, "")))
    for case_id, value, text in [
        ("minimum-leaf-not-before-leading-zero", "0" + str(NOW - 3600), "has a leading zero."),
        ("minimum-leaf-not-before-negative", "-1", "is negative."),
        ("minimum-leaf-not-before-fraction", str(NOW - 3600) + ".5", "has a fraction."),
        ("minimum-leaf-not-before-17-digits", "10000000000000000", "has 17 digits."),
        ("minimum-leaf-not-before-over-2-53", str(2 ** 53), "is 2^53, more than 2^53 - 1."),
    ]:
        add(response_case(case_id, "values", False, "minimum-leaf-not-before-syntax",
                          "The covered `x-datadog-feature-flags-minimum-leaf-not-before` " + text,
                          response_extra=[[MINIMUM_LEAF, value]]))
    add(response_case("valid-minimum-leaf-not-before-zero", "values", True, None,
                      "The covered `x-datadog-feature-flags-minimum-leaf-not-before` is `0`.",
                      response_extra=[[MINIMUM_LEAF, "0"]]))
    add(response_case("minimum-leaf-not-before-malformed-not-covered", "values", True, None,
                      "`x-datadog-feature-flags-minimum-leaf-not-before` has a leading zero and is not covered. "
                      "The SDK does not read it (rule 4).", response_extra=[[MINIMUM_LEAF, "0" + str(NOW - 3600)]],
                      components=drop((MINIMUM_LEAF, False))))


NO_V1_INTENT = {"signer-accept-signature-missing", "signer-no-signing-headers", "signer-accept-signature-wrong-tag",
                "signer-accept-signature-other-label", "signer-accept-signature-without-tag",
                "signer-accept-signature-not-rfc8941"}


def skip_reason(entry):
    """PROFILE.md "Skip reason": the `x-datadog-feature-flags-signing-skipped` value, or None."""
    reason = entry["refusal_reason"]
    if reason is None or entry.get("no_v1_intent"):
        return None
    if reason == "request-digest":
        missing = not field_values(entry["request"]["headers"], "content-digest")
        return "request_digest_missing" if missing else "request_digest_mismatch"
    if reason in ("credential", "key-mismatch"):
        return "signing_unavailable"
    return "invalid_request"


def signing_cases(cases):
    """README "Signer rules"."""
    by_id = {case["id"]: case for case in cases}
    result = []

    def add(case_id, description, credential_names, expected, reason=None, request=None, origin_extra=(),
            anchor=None, credential=None, source=None, material=None, anchor_der=None, now=NOW):
        names = [credential_names] if isinstance(credential_names, str) else credential_names
        cred = credential or (material.json if material else CREDENTIALS[names[0]].json)
        request = request or make_request(case_id)
        entry = {"id": case_id, "description": description, "credential": cred,
                 "credential_source": source or names, "now": now, "site": SITE, "request": request,
                 "origin_response": {"status": 200, "headers": [["content-type", "application/json"],
                                                                ["cache-control", "no-store, no-transform"],
                                                                *[list(pair) for pair in origin_extra]],
                                     "body_base64": encode(RESPONSE_BODY)},
                 "expected_signing": expected, "refusal_reason": reason}
        if anchor_der is not None:
            entry["anchor_der_base64"] = encode(anchor_der)
        elif anchor is not None:
            entry["anchor_der_base64"] = encode(ROOTS[anchor])
        if expected:
            example = response_case(case_id, "signing", True, None, "", credential=names[0],
                                    anchor=anchor or "root-a.pem", request=request, response_extra=origin_extra,
                                    now=now, material=material, anchor_der=anchor_der)
            entry["example_response"] = example["response"]
        result.append(entry)

    add("signer-valid-key-pair", "One intermediate.", "one-intermediate.json", True)
    add("signer-two-intermediates", "Two intermediates.", "two-intermediates.json", True)
    add("signer-rotated-lower-intermediate", "A rotated lower intermediate.", "rotated-lower-intermediate.json", True)
    add("signer-backup-root", "Two intermediates under root B.", "backup-root.json", True, anchor="root-b.pem")
    add("signer-root-eku-ffe", "A root whose EKU is the FFE EKU only, without codeSigning or anyExtendedKeyUsage. "
        "libdd-rc does not check the EKU of the pinned root.", "root-eku-chain.json", True, anchor="root-eku-ffe.pem")
    add("signer-flag-selection-ignored", "The origin sends `dd-flag-selection-ignored`. The signer covers it.",
        "one-intermediate.json", True,
        request=make_request("signer-flag-selection-ignored", body=SELECTION_REQUEST_BODY),
        origin_extra=[[IGNORED, "invalid_tag"]])
    add("signer-gate-headers", "The request has `authorization`, `dd-assignment-token`, `dd-service` and `x-rkyv`. "
        "The signer covers each one (rule 3).", "one-intermediate.json", True,
        request=with_headers("signer-gate-headers", [["authorization", "Bearer synthetic-opaque-value"],
                                                     ["dd-assignment-token", "synthetic-assignment-token"],
                                                     ["dd-service", "synthetic-service"], ["x-rkyv", "true"]]))
    add("signer-ipv6", "An IPv6 host with a port.", "one-intermediate.json", True,
        request=make_request("signer-ipv6", url="https://[2001:db8::1]:8443/precompute/assignments"))
    add("signer-request-digest-mismatch", "The request `Content-Digest` does not match the body. A MITM changed the "
        "body and kept the header. The signer must refuse.", "one-intermediate.json", False, "request-digest",
        request=make_request("signer-request-digest-mismatch", digest_body=REQUEST_BODY + b" "))
    add("signer-request-digest-missing", "The request has no `Content-Digest`.", "one-intermediate.json", False,
        "request-digest", request=set_request("content-digest", None)(make_request("signer-request-digest-missing")))
    add("signer-request-digest-sha512", "The request `Content-Digest` has only `sha-512`.",
        "one-intermediate.json", False, "request-digest",
        request=set_request("content-digest", "sha-512=:" + encode(hashlib.sha512(REQUEST_BODY).digest()) + ":")(
            make_request("signer-request-digest-sha512")))
    add("signer-accept-signature-missing", "The request has no `Accept-Signature`.", "one-intermediate.json", False,
        "accept-signature",
        request=set_request("accept-signature", None)(make_request("signer-accept-signature-missing")))
    add("signer-no-signing-headers", "The request has no `Accept-Signature` and no `Content-Digest`, as from an SDK "
        "that does not ask for a signature. No v1 intent, so no skip header.", "one-intermediate.json", False,
        "accept-signature", request=set_request("content-digest", None)(set_request("accept-signature", None)(
            make_request("signer-no-signing-headers"))))
    nonce = nonce_for("signer-accept-signature")
    for case_id, value, text in [
        ("signer-accept-signature-wrong-tag", accept_signature(nonce, tag=TAG[:-2] + "v2"), "the prototype `.v2` tag"),
        ("signer-accept-signature-wrong-alg", accept_signature(nonce, alg="ecdsa-p384-sha384"), "another `alg`"),
        ("signer-accept-signature-bad-nonce", accept_signature(nonce.upper()), "an uppercase nonce"),
        ("signer-accept-signature-other-label", accept_signature(nonce).replace("feature-flags=", "sig1=", 1),
         "only the label `sig1`"),
        ("signer-accept-signature-extra-parameter", accept_signature(nonce) + ";created=1",
         "a `created` parameter"),
        ("signer-accept-signature-extra-component",
         accept_signature(nonce, REQUIRED + [component("dd-application-id", True)]), "an extra allowed component"),
        ("signer-accept-signature-duplicate-component",
         accept_signature(nonce, REQUIRED + [component("dd-client-token", True)]), "a duplicate component"),
        ("signer-accept-signature-second-label", accept_signature(nonce) + ', sig1=("@status");nonce="' + nonce + '"',
         "a second member with another label"),
        ("signer-accept-signature-second-ffe-member", accept_signature(nonce) + ", " + accept_signature(nonce),
         "a second `feature-flags` member"),
        ("signer-accept-signature-without-tag", accept_signature(nonce).replace(f';tag="{TAG}"', ""), "no `tag`"),
        ("signer-accept-signature-without-alg", accept_signature(nonce).replace(f';alg="{ALG}"', ""), "no `alg`"),
        ("signer-accept-signature-without-nonce", accept_signature(nonce).replace(f';nonce="{nonce}"', ""),
         "no `nonce`"),
        ("signer-accept-signature-expires-parameter", accept_signature(nonce) + ";expires=1",
         "an `expires` parameter"),
        ("signer-accept-signature-keyid-parameter", accept_signature(nonce) + ';keyid="synthetic"',
         "a `keyid` parameter"),
        ("signer-accept-signature-not-rfc8941", accept_signature(nonce).replace("feature-flags=(", "feature-flags=((", 1),
         "a value that is not valid RFC 8941"),
        ("signer-accept-signature-component-not-allowed",
         accept_signature(nonce, REQUIRED + [component("traceparent", True)]), "a component outside the allowed set"),
    ]:
        add(case_id, f"`Accept-Signature` has {text}.", "one-intermediate.json", False, "accept-signature",
            request=set_request("accept-signature", value)(make_request(case_id)))
    add("signer-request-digest-two-members", "The request `Content-Digest` has `sha-512` and `sha-256`.",
        "one-intermediate.json", False, "request-digest",
        request=set_request("content-digest", "sha-512=:" + encode(hashlib.sha512(REQUEST_BODY).digest()) + ":, " +
                            digest_value(REQUEST_BODY))(make_request("signer-request-digest-two-members")))
    for case_id, value, text in [
        ("signer-request-digest-parameter", digest_value(REQUEST_BODY) + ";a=1",
         "the correct digest with a parameter on the `sha-256` member"),
        ("signer-request-digest-unpadded", "sha-256=:" + unpadded(sha256(REQUEST_BODY)) + ":",
         "the correct digest without its `=` padding"),
        ("signer-request-digest-nonzero-pad-bits", "sha-256=:" + pad_bits(sha256(REQUEST_BODY)) + ":",
         "the correct digest with a pad bit set in the last base64 character"),
    ]:
        add(case_id, f"The request `Content-Digest` has {text}.", "one-intermediate.json", False, "request-digest",
            request=set_request("content-digest", value)(make_request(case_id)))
    add("signer-duplicate-request-header", "The request has two `dd-application-id` field lines.",
        "one-intermediate.json", False, "duplicate-request-header",
        request=with_headers("signer-duplicate-request-header", [["dd-application-id", "synthetic-app"]]))
    for case_id, value, text in [("signer-request-header-not-ascii", "caf\u00e9", "a character outside printable ASCII"),
                                 ("signer-request-header-comma", "a,b", "a comma")]:
        add(case_id, f"The request `dd-service` has {text} (rule 5).", "one-intermediate.json", False,
            "request-header-value", request=with_headers(case_id, [["dd-service", value]]))
    add("signer-component-absent", "`Accept-Signature` lists `dd-client-token`. The request has none.",
        "one-intermediate.json", False, "component-absent",
        request=set_request("dd-client-token", None)(make_request("signer-component-absent")))
    one, two = CREDENTIALS["one-intermediate.json"], CREDENTIALS["two-intermediates.json"]
    add("signer-private-key-mismatch", "The leaf of one-intermediate.json with the key of two-intermediates.json.",
        "one-intermediate.json", False, "key-mismatch",
        credential=dict(one.json, private_key_pkcs8_der_base64=two.json["private_key_pkcs8_der_base64"]),
        source=["one-intermediate.json", "two-intermediates.json"])
    add("signer-leaf-without-ffe-eku", "The leaf EKU is `serverAuth` only, without `codeSigning`.", "server-auth-leaf.json",
        False, "credential")
    add("signer-missing-middle-intermediate", "The chain lacks the upper intermediate.",
        "missing-upper-intermediate.json", False, "credential")
    add("signer-unrelated-root", "The chain is under a root that is not pinned.", "unrelated-root.json", False,
        "credential")
    add("signer-root-pathlen-below-chain-length", "The root path length is 0. libdd-rc does not check it.",
        "root-eku-chain.json", True, anchor="root-pathlen-0.pem")
    add("signer-empty-intermediates", "The credential has no intermediates.", "one-intermediate.json", False,
        "credential", credential=dict(one.json, intermediates_der_base64=[]))
    legacy = {key: value for key, value in one.json.items() if key != "intermediates_der_base64"}
    legacy["intermediate_der_base64"] = one.json["intermediates_der_base64"][0]
    add("signer-legacy-intermediate-field", "The credential has the removed `intermediate_der_base64` field.",
        "one-intermediate.json", False, "credential", credential=legacy)
    # Rule 8 signer cases with built certificates (v1_certificates.py).
    _, certificate_signers = certificate_specs()
    for item in certificate_signers:
        material = Material(item["leaf"], item["chain"])
        material.json["generation"] = item["case_id"]
        add(item["case_id"], item["text"], "one-intermediate.json", item["expected"],
            None if item["expected"] else "credential", material=material, anchor_der=item["anchor"].der,
            now=item["now"], source=["response-signing/v1_certificates.py"])
    for entry in result:
        assert entry["expected_signing"] == ("example_response" in entry)
        if entry["refusal_reason"] == "accept-signature":
            # PROFILE.md "Request": an unparsable Accept-Signature, or one without an
            # `feature-flags` member that has the v1 tag, shows no v1 intent (custom-transcript design rules apply).
            entry["no_v1_intent"] = entry["id"] in NO_V1_INTENT
        entry["skip_reason"] = skip_reason(entry)
    assert all(case["id"] not in by_id for case in result)
    return result


# ---------------------------------------------------------------------------
# Rule 8 cases with their own certificates (v1_certificates.py). They port the
# custom-transcript design chain and certificate cases and its five supplements.

PKI_NOW = pki.timestamp("2026-10-27T01:00:00")
ROOT_NAME = "SYNTHETIC RESPONSE SIGNING V1 TEST ROOT - NOT FOR PRODUCTION"
PKI_ROOT = pki.make_root("root", ROOT_NAME)
PKI_INTERMEDIATE = pki.make_ca("intermediate-2026", "Synthetic Intermediate 2026", PKI_ROOT,
                               "2026-10-01T00:00:00", "2027-10-01T00:00:00", path_length=0)
PKI_LEAF = pki.make_leaf("leaf-2026", PKI_INTERMEDIATE)
PKI_UPPER = pki.make_ca("upper-2026", "Synthetic Upper Intermediate 2026", PKI_ROOT,
                        "2026-09-15T00:00:00", "2028-09-15T00:00:00", path_length=1)
PKI_LOWER = pki.make_ca("lower-2026", "Synthetic Lower Intermediate 2026", PKI_UPPER,
                        "2026-10-01T00:00:00", "2027-04-01T00:00:00", path_length=0)
PKI_LOWER_LEAF = pki.make_leaf("leaf-lower-2026", PKI_LOWER)


def certificate_specs():
    """Return (response specs, signer specs). Each spec is a dict of response_case inputs."""
    root, intermediate, upper, lower_two = PKI_ROOT, PKI_INTERMEDIATE, PKI_UPPER, PKI_LOWER
    make_ca, make_leaf, make_root = pki.make_ca, pki.make_leaf, pki.make_root
    specs, signers = [], []

    def spec(case_id, leaf, chain, accept, reason, text, anchor=root, now=PKI_NOW, **extra):
        specs.append(dict(case_id=case_id, leaf=leaf, chain=chain, accept=accept, reason=reason, text=text,
                          anchor=anchor, now=now, **extra))

    def signer(case_id, leaf, chain, expected, text, anchor=root, now=PKI_NOW, key=None):
        signers.append(dict(case_id=case_id, leaf=leaf, chain=chain, expected=expected, text=text,
                            anchor=anchor, now=now, key=key))

    # Accepted chains.
    rotated = make_leaf("leaf-2026-rotated", intermediate, "2026-10-28T00:00:00", "2026-10-31T00:00:00")
    spec("valid-rotated-leaf", rotated, [intermediate], True, None, "A rotated leaf under the same intermediate.",
         now=pki.timestamp("2026-10-28T01:00:00"))
    later = make_ca("intermediate-2032", "Synthetic Intermediate 2032", root,
                    "2032-08-01T00:00:00", "2033-08-01T00:00:00", path_length=0)
    later_leaf = make_leaf("leaf-2032", later, "2032-10-27T00:00:00", "2032-10-30T00:00:00")
    spec("valid-2032-rotated-intermediate-no-history", later_leaf, [later], True, None,
         "A 2032 intermediate and leaf. The verifier needs no history of earlier intermediates.",
         now=pki.timestamp("2032-10-27T01:00:00"))
    top = make_ca("three-top", "Synthetic Three Level Top", root,
                  "2026-09-15T00:00:00", "2028-09-15T00:00:00", path_length=2)
    middle = make_ca("three-middle", "Synthetic Three Level Middle", top,
                     "2026-09-20T00:00:00", "2028-03-20T00:00:00", path_length=1)
    lower = make_ca("three-lower", "Synthetic Three Level Lower", middle,
                    "2026-10-01T00:00:00", "2027-04-01T00:00:00", path_length=0)
    three_leaf = make_leaf("leaf-three", lower)
    spec("valid-three-intermediates", three_leaf, [lower, middle, top], True, None, "Three intermediates.")
    signer("signer-three-intermediates", three_leaf, [lower, middle, top], True, "Three intermediates.")
    leaf = make_leaf("valid-leaf-eku-ffe-and-other-oids", intermediate,
                     purposes=(pki.CODE_SIGNING_EKU, pki.FFE_EKU, pki.OTHER_PRODUCT_EKU))
    spec("valid-leaf-eku-ffe-and-other-oids", leaf, [intermediate], True, None,
         "The leaf EKU has codeSigning, the FFE EKU and another OID. The leaf EKU contains codeSigning.")
    for case_id, purposes, text in [
            ("valid-intermediate-eku-code-signing", (pki.CODE_SIGNING_EKU,), "codeSigning"),
            ("valid-intermediate-eku-code-signing-and-ffe", (pki.CODE_SIGNING_EKU, pki.FFE_EKU), "codeSigning and FFE"),
            ("intermediate-eku-ffe", (pki.FFE_EKU,), "the FFE EKU only"),
            ("intermediate-eku-any", (pki.ANY_EKU,), "anyExtendedKeyUsage only")]:
        parent = make_ca(case_id, case_id, root, "2026-10-01T00:00:00", "2027-10-01T00:00:00", purposes=purposes)
        accept = case_id.startswith("valid-")
        spec(case_id, make_leaf(case_id + "-leaf", parent), [parent], accept, None if accept else "intermediate-eku",
             f"The intermediate EKU is {text}." + ("" if accept else " An issuer EKU must have codeSigning."))
    spec("valid-leaf-eku-missing", make_leaf("valid-leaf-eku-missing", intermediate, purposes=None), [intermediate],
         True, None, "The leaf has no EKU. An EKU is checked only when it is present, as in libdd-rc.")
    spec("valid-leaf-eku-code-signing-and-ffe",
         make_leaf("valid-leaf-eku-code-signing-and-ffe", intermediate, purposes=(pki.CODE_SIGNING_EKU, pki.FFE_EKU)),
         [intermediate], True, None, "The leaf EKU is codeSigning and the FFE EKU.")
    for case_id, path_length, accept in [("valid-intermediate-pathlen-255", 255, True),
                                         ("intermediate-pathlen-256", 256, False)]:
        parent = make_ca(case_id, case_id, root, "2026-10-01T00:00:00", "2027-10-01T00:00:00", path_length=path_length)
        spec(case_id, make_leaf(case_id + "-leaf", parent), [parent], accept,
             None if accept else "intermediate-path-length",
             f"The only intermediate has path length {path_length}. The largest allowed value is 255.")
    spec("root-aki-absent", PKI_LEAF, [intermediate], False, "key-identifier",
         "The pinned root has an SKI and no AKI. libdd-rc requires an AKI on the root too.",
         anchor=make_root("root-aki-absent", ROOT_NAME, root.key, authority=False))
    spec("root-ski-absent", PKI_LEAF, [intermediate], False, "key-identifier",
         "The pinned root has no SKI. The root needs an SKI.",
         anchor=make_root("root-ski-absent", ROOT_NAME, root.key, subject_id=False))
    parent = make_ca("intermediate-pathlen-one", "intermediate-pathlen-one", root,
                     "2026-10-01T00:00:00", "2027-10-01T00:00:00", path_length=1)
    spec("intermediate-pathlen-one", make_leaf("intermediate-pathlen-one-leaf", parent), [parent], True, None,
         "The only intermediate has path length 1.")
    spec("valid-root-pathlen-equals-chain-length", PKI_LOWER_LEAF, [lower_two, upper], True, None,
         "The root path length is 2, the chain length.",
         anchor=make_root("root-pathlen-2", ROOT_NAME, root.key, path_length=2))
    lower_direct = make_ca("lower-2026-direct", "Synthetic Lower Intermediate 2026", root,
                           "2026-10-01T00:00:00", "2027-04-01T00:00:00", key=lower_two.key)
    spec("valid-cross-issued-lower-intermediate", PKI_LOWER_LEAF, [lower_direct], True, None,
         "The same lower key and name, issued directly by the root, is a second valid path.")
    spec("valid-leaf-lifetime-at-limit",
         make_leaf("valid-leaf-lifetime-at-limit", intermediate, not_after="2027-02-24T00:05:00"),
         [intermediate], True, None, "The leaf spans exactly 10368300 seconds (120 days and 5 minutes).")

    # Certificate-profile rejections.
    spec("direct-leaf-under-root", make_leaf("direct-leaf", root), [intermediate], True, None,
         "The root issued the leaf, and the chain has an unused intermediate. libdd-rc ignores it.")
    for case_id, options, reason, text in [
        ("leaf-ca-true", dict(basic=pki.ca_basic_constraints(0), usage=pki.CA_KEY_USAGE), "leaf-basic-constraints",
         "The leaf is a CA."),
        ("leaf-eku-any-extended-key-usage", dict(purposes=(pki.FFE_EKU, pki.ANY_EKU)), "leaf-eku",
         "The leaf EKU has the FFE EKU and anyExtendedKeyUsage, and no codeSigning."),
        ("leaf-eku-ffe-only", dict(purposes=(pki.FFE_EKU,)), "leaf-eku", "The leaf EKU is the FFE EKU only."),
        ("leaf-eku-any-only", dict(purposes=(pki.ANY_EKU,)), "leaf-eku",
         "The leaf EKU is anyExtendedKeyUsage only. webpki does not treat it as a wildcard."),
        ("leaf-ski-15-bytes", dict(subject_id=b"\x42" * 15), "key-identifier", "The leaf SKI has 15 bytes."),
        ("leaf-ski-65-bytes", dict(subject_id=b"\x42" * 65), "key-identifier", "The leaf SKI has 65 bytes."),
        ("leaf-ski-equals-intermediate-ski", dict(subject_id=intermediate.key.identifier), "key-identifier",
         "The leaf SKI is the intermediate SKI."),
        ("leaf-unknown-critical-extension",
         dict(extra=[pki.extension(pki.oid("1.2.3.4.5.6.7"), b"\x05\x00", True)]), "critical-extension",
         "The leaf has an unknown critical extension."),
        ("leaf-issuer-name-mismatch", dict(issuer_name=pki.utf8_name("Different Issuer Name")), "chain-name",
         "The leaf issuer name is not the intermediate subject."),
        ("leaf-aki-mismatch", dict(authority=b"\x42" * 20), "key-identifier",
         "The leaf authority key identifier does not match the intermediate."),
    ]:
        spec(case_id, make_leaf(case_id, intermediate, **options), [intermediate], False, reason, text)
    # libdd-rc does not check the leaf keyUsage, does not apply the nameConstraints
    # of the leaf, and does not require a certificate to lie inside the validity of
    # its issuer.
    for case_id, options, text in [
        ("leaf-wrong-key-usage", dict(usage=b"\x03\x02\x05\xa0"),
         "The leaf key usage is not digitalSignature only. libdd-rc does not check it."),
        ("leaf-unsupported-name-constraints",
         dict(extra=[pki.extension(pki.oid("2.5.29.30"),
                                   bytes.fromhex("3015a0133011820f726573747269637465642e74657374"), True)]),
         "The leaf has name constraints. libdd-rc applies only those of the CAs."),
    ]:
        spec(case_id, make_leaf(case_id, intermediate, **options), [intermediate], True, None, text)
    spec("leaf-lifetime-over-limit",
         make_leaf("leaf-lifetime-over-limit", intermediate, not_after="2027-02-24T00:05:01"),
         [intermediate], False, "leaf-lifetime", "The leaf spans 10368301 seconds.")
    early = make_leaf("leaf-starts-before-intermediate", intermediate, "2026-09-30T00:00:00", "2026-10-30T00:00:00")
    spec("leaf-starts-before-intermediate", early, [intermediate], True, None,
         "The leaf starts before the intermediate. libdd-rc does not check that the validity nests.")
    for case_id, options, reason, text in [
        ("intermediate-ca-false", dict(basic=b"\x30\x00"), "intermediate-basic-constraints",
         "The intermediate is not a CA."),
        ("intermediate-wrong-eku", dict(purposes=("1.3.6.1.5.5.7.3.1",)), "intermediate-eku",
         "The intermediate EKU is serverAuth only."),
        ("intermediate-ski-absent", dict(subject_id=b""), "key-identifier", "The intermediate has no SKI."),
        ("intermediate-aki-absent", dict(authority=b""), "key-identifier", "The intermediate has no AKI."),
        ("intermediate-aki-mismatch", dict(authority=b"\x42" * 20), "key-identifier",
         "The intermediate AKI does not match the root SKI."),
    ]:
        parent = make_ca(case_id, case_id, root, "2026-10-01T00:00:00", "2027-10-01T00:00:00", **options)
        spec(case_id, make_leaf(case_id + "-leaf", parent), [parent], False, reason, text)
    # libdd-rc accepts an intermediate without a path length or without cRLSign.
    for case_id, options, text in [
        ("intermediate-pathlen-absent", dict(path_length=None), "The intermediate has no path length."),
        ("intermediate-ku-missing-crl-sign", dict(usage=b"\x03\x02\x02\x04"),
         "The intermediate key usage lacks cRLSign."),
    ]:
        parent = make_ca(case_id, case_id, root, "2026-10-01T00:00:00", "2027-10-01T00:00:00", **options)
        spec(case_id, make_leaf(case_id + "-leaf", parent), [parent], True, None, text)
    short_upper = make_ca("upper-pathlen-zero", "Synthetic Upper Intermediate 2026", root,
                          "2026-09-15T00:00:00", "2028-09-15T00:00:00", path_length=0, key=upper.key)
    spec("intermediate-pathlen-too-small-at-index-1", PKI_LOWER_LEAF, [lower_two, short_upper], False,
         "intermediate-path-length", "The upper intermediate has path length 0 at index 1.")
    spec("root-pathlen-below-chain-length", PKI_LOWER_LEAF, [lower_two, upper], True, None,
         "The root path length is 1, below the chain length. libdd-rc does not check it.",
         anchor=make_root("root-pathlen-1", ROOT_NAME, root.key, path_length=1))
    # The signature covers the chain [lower, upper]. The response carries the other
    # valid path, so the chain is valid but the signature base differs.
    other_chain = encode(lower_direct.der)
    spec("chain-differs-from-signed-chain", PKI_LOWER_LEAF, [lower_two, upper], False, "signature-mismatch",
         "The chain header changed after signing to another valid path.",
         mutate=set_response(SIGNING_CHAIN, other_chain))
    q1 = make_ca("four-1", "Synthetic Four Level 1", root, "2026-09-15T00:00:00", "2028-09-15T00:00:00",
                 path_length=3)
    q2 = make_ca("four-2", "Synthetic Four Level 2", q1, "2026-09-16T00:00:00", "2028-09-14T00:00:00",
                 path_length=2)
    q3 = make_ca("four-3", "Synthetic Four Level 3", q2, "2026-09-17T00:00:00", "2028-09-13T00:00:00",
                 path_length=1)
    q4 = make_ca("four-4", "Synthetic Four Level 4", q3, "2026-10-01T00:00:00", "2027-04-01T00:00:00")
    signer("signer-four-intermediates", make_leaf("leaf-four", q4), [q4, q3, q2, q1], True,
           "Four intermediates: the chain may have up to six.")
    signer("signer-reversed-chain", PKI_LOWER_LEAF, [upper, lower_two], True,
           "The chain is in reverse order. libdd-rc builds the path by AKI.")

    # Supplement: isolated certificate rules.
    small_root = pki.small_root("isolated", "SYNTHETIC ISOLATED ROOT")
    small_intermediate = pki.small_ca("isolated-intermediate", small_root, "SYNTHETIC ISOLATED INTERMEDIATE")
    no_ca_flag = pki.small_ca("isolated-intermediate-ca-false", small_root, "SYNTHETIC ISOLATED INTERMEDIATE",
                              basic=b"\x30\x03\x02\x01\x00")
    key = pki.Key("isolated-leaf")
    name = "SYNTHETIC ISOLATED LEAF"
    padding = pki.extension(pki.oid("1.2.3.4"), pki.octet(b"\x00" * 3840))
    for case_id, leaf, parent, reason, text in [
        ("isolated-valid", pki.small_leaf("isolated-valid", key, small_intermediate, name), small_intermediate,
         None, "The control of the isolated certificate rules."),
        ("isolated-oversized-certificate",
         pki.small_leaf("isolated-oversized-certificate", key, small_intermediate, name, extra=[padding]),
         small_intermediate, "certificate-size", "A noncritical extension pads the leaf past 4096 bytes."),
        ("isolated-leaf-ca-true",
         pki.small_leaf("isolated-leaf-ca-true", key, small_intermediate, name, basic=b"\x30\x03\x01\x01\xff"),
         small_intermediate, "leaf-basic-constraints", "Only the leaf CA flag changes."),
        ("isolated-intermediate-ca-false", pki.small_leaf("isolated-intermediate-ca-false", key, no_ca_flag, name),
         no_ca_flag, "intermediate-basic-constraints",
         "The intermediate omits the CA flag. It keeps CA key usage and path length 0."),
    ]:
        assert reason != "certificate-size" or len(leaf.der) > 4096
        spec(case_id, leaf, [parent], reason is None, reason, text, anchor=small_root, now=pki.SUPPLEMENT_NOW)
        signer("signer-" + case_id, leaf, [parent], reason is None, text, anchor=small_root,
               now=pki.SUPPLEMENT_NOW)

    # Supplement: nested DER.
    nested_root = pki.small_root("nested-der", "SYNTHETIC NESTED DER ROOT")
    nested_intermediate = pki.small_ca("nested-der-intermediate", nested_root, "SYNTHETIC NESTED DER INTERMEDIATE")
    key = pki.Key("nested-der-leaf")
    for case_id, value, accept, text in [
        ("valid-nested-integer", b"\x30\x03\x02\x01\x01", True, "A canonical INTEGER in an extension."),
        ("nonminimal-nested-integer", b"\x30\x04\x02\x02\x00\x01", True,
         "A nonminimal INTEGER in an extension that libdd-rc does not read. libdd-rc accepts it.")]:
        leaf = pki.small_leaf(case_id, key, nested_intermediate, "SYNTHETIC NESTED DER LEAF",
                              extra=[pki.extension(pki.oid("1.2.3.4"), value)])
        spec(case_id, leaf, [nested_intermediate], accept, None if accept else "certificate-encoding", text,
             anchor=nested_root, now=pki.SUPPLEMENT_NOW)
        signer("signer-" + case_id, leaf, [nested_intermediate], accept, text, anchor=nested_root,
               now=pki.SUPPLEMENT_NOW)

    # Supplements: subject DER and extension profile, with the corpus root and intermediate. The
    # custom-transcript design used the leaf key for all three, so the leaf SKI was the SKI of its issuer.
    shared = PKI_LEAF.key
    shared_root, shared_intermediate = root, intermediate
    leaf_base = [pki.extension(pki.BASIC_CONSTRAINTS, b"\x30\x00", True),
                 pki.extension(pki.KEY_USAGE, pki.LEAF_KEY_USAGE, True)]
    ski = pki.extension(pki.SUBJECT_KEY_ID, pki.octet(shared.identifier))
    aki = pki.extension(pki.AUTHORITY_KEY_ID, pki.sequence(pki.tlv(0x80, shared_intermediate.key.identifier)))
    eku = pki.extension(pki.EXTENDED_KEY_USAGE, pki.eku_value([pki.CODE_SIGNING_EKU]))
    leaf_base.append(pki.site_san())
    for case_id, value, accept, text in [
        ("canonical-subject-integer", b"\x01", True, "The leaf subject has a canonical INTEGER attribute."),
        ("nonminimal-subject-integer", b"\x00\x01", True,
         "The leaf subject has a nonminimal INTEGER attribute. libdd-rc accepts it.")]:
        name = pki.sequence(pki.tlv(0x31, pki.sequence(pki.oid("1.2.3.4"), pki.tlv(0x02, value))))
        leaf = pki.issue("leaf-2026", shared, name, shared_intermediate.key, shared_intermediate.name,
                         "2026-10-27T00:00:00", "2026-10-30T00:00:00", leaf_base + [ski, aki, eku])
        spec(case_id, leaf, [shared_intermediate], accept, None if accept else "certificate-encoding", text,
             anchor=shared_root)
        signer("signer-" + case_id, leaf, [shared_intermediate], accept, text, anchor=shared_root)
    for case_id, ski_value, aki_value, extra, accept, text in [
        ("extension-profile-valid", ski, aki, [], True, "The control of the extension profile."),
        ("noncritical-policy-mappings", ski, aki,
         [pki.extension(pki.oid("2.5.29.33"), bytes.fromhex("300c300a06032a030406032a0305"))], True,
         "The leaf has noncritical policy mappings. libdd-rc ignores them."),
        ("empty-authority-key-identifier", ski, pki.extension(pki.AUTHORITY_KEY_ID, b"\x30\x00"), [], False,
         "The authority key identifier is empty."),
        ("empty-authority-key-value", ski, pki.extension(pki.AUTHORITY_KEY_ID, b"\x30\x02\x80\x00"), [], False,
         "The authority key identifier value is empty."),
        ("empty-subject-key-identifier", pki.extension(pki.SUBJECT_KEY_ID, b"\x04\x00"), aki, [], False,
         "The subject key identifier is empty."),
        ("absent-key-identifiers", None, None, [], False, "The leaf has no SKI and no AKI."),
        ("absent-subject-key-identifier", None, aki, [], False, "The leaf has no SKI."),
        ("absent-authority-key-identifier", ski, None, [], False, "The leaf has no AKI."),
    ]:
        extensions = leaf_base + [item for item in (ski_value, aki_value) if item is not None] + [eku] + extra
        leaf = pki.issue("leaf-2026", shared, PKI_LEAF.name, shared_intermediate.key, shared_intermediate.name,
                         "2026-10-27T00:00:00", "2026-10-30T00:00:00", extensions)
        reason = None if accept else ("unsupported-constraint" if extra else "key-identifier")
        spec(case_id, leaf, [shared_intermediate], accept, reason, text, anchor=shared_root)
        signer("signer-" + case_id, leaf, [shared_intermediate], accept, text, anchor=shared_root)

    # Supplement: near expiry, with the corpus PKI.
    end = PKI_LEAF.not_after
    for remaining in [301, 299]:
        spec(f"leaf-expires-in-{remaining}-seconds", PKI_LEAF, [intermediate], True, None,
             f"The leaf has {remaining} seconds left. The proof expires at min(created + 300, leaf end).",
             now=end - remaining)
    for case_id, now, expected, text in [
        ("signer-leaf-expires-in-301-seconds", end - 301, True, "The leaf has 301 seconds left."),
        ("signer-leaf-expires-in-300-seconds", end - 300, True, "The leaf has 300 seconds left."),
        ("signer-leaf-expires-in-299-seconds", end - 299, True,
         "The leaf has 299 seconds left. The signer clips the proof to the leaf end."),
        ("signer-leaf-expires-in-1-seconds", end - 1, True, "The leaf has 1 second left."),
        ("signer-at-leaf-expiry", end, False, "The leaf expires now. The signer must refuse."),
    ]:
        signer(case_id, PKI_LEAF, [intermediate], expected, text, now=now)
    return specs, signers


def certificate_cases(cases):
    specs, _ = certificate_specs()
    for item in specs:
        cases.append(response_case(item["case_id"], "certificates", item["accept"], item["reason"], item["text"],
                                   v1_case=item["case_id"], now=item["now"],
                                   material=Material(item["leaf"], item["chain"]),
                                   anchor_der=item["anchor"].der, mutate=item.get("mutate")))


def corpus():
    cases = []
    ported(cases)
    components_cases(cases)
    parameter_cases(cases)
    label_cases(cases)
    signature_byte_cases(cases)
    digest_cases(cases)
    structured_field_cases(cases)
    value_cases(cases)
    request_cases(cases)
    proof_value_cases(cases)
    certificate_cases(cases)
    for case in cases:
        # PROFILE.md rule 6: stacks that join repeated lines can report another
        # rule code. sdk_reason stays normative. Set after every change to the bytes.
        if not case["expected_accept"] and repeated_lines(case):
            case["rule_code_informative"] = True
    ids = [case["id"] for case in cases]
    assert len(ids) == len(set(ids)), [name for name in ids if ids.count(name) > 1]
    return {"schema_version": 1, "profile": "response-signing/v1/PROFILE.md", "synthetic": True,
            "now": NOW, "anchor": "root-a.pem", "anchor_der_base64": encode(ROOTS["root-a.pem"]),
            "cases": cases, "signing_cases": signing_cases(cases)}


def generate():
    value = corpus()
    raw = (json.dumps(value, indent=2) + "\n").encode()
    groups = {}
    for case in value["cases"]:
        entry = groups.setdefault(case["group"], {"accepted": 0, "rejected": 0})
        entry["accepted" if case["expected_accept"] else "rejected"] += 1
    signers = value["signing_cases"]
    manifest = {"schema_version": 1, "generator": "response-signing/generate-v1.py", "files": {"corpus.json": {
        "sha256": hashlib.sha256(raw).hexdigest(), "response_cases": len(value["cases"]),
        "accepted": sum(case["expected_accept"] for case in value["cases"]),
        "spec_reading_cases": sum("spec_reading" in case for case in value["cases"]),
        "signing_cases": len(signers), "signing_accepted": sum(case["expected_signing"] for case in signers),
        "groups": dict(sorted(groups.items()))}},
        "chain_manifest_sha256": hashlib.sha256((CHAIN / "manifest.json").read_bytes()).hexdigest()}
    return {"corpus.json": raw, "manifest.json": (json.dumps(manifest, indent=2) + "\n").encode()}


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--check", action="store_true", help="fail if a committed file differs from the output")
    args = parser.parse_args()
    differences = []
    for name, raw in generate().items():
        path = DIRECTORY / name
        if args.check:
            if not path.exists() or path.read_bytes() != raw:
                differences.append(name)
        else:
            path.write_bytes(raw)
        print(f"{name}: {'checked' if args.check else 'written'} ({len(raw)} bytes)")
    if differences:
        raise SystemExit("regeneration differs: " + ", ".join(differences))


if __name__ == "__main__":
    main()
