"""Certificate builder for the response-signing v1 chain and certificate cases.

The custom-transcript design generator had this code. generate-v1.py uses it for the
rule 8 cases that need their own certificates, and for the P-256 arithmetic and
DER helpers. The key labels and serial seeds are those of the custom-transcript
design corpus. Each leaf EKU has codeSigning, and each certificate has an SKI,
and each leaf and intermediate an AKI, so the bytes differ from that corpus.
"""
import calendar
import hashlib
import hmac

# Sample OIDs, not Datadog-owned (1.3.6.1.4.1.99999). The profile has no FFE EKU:
# these appear in certificates only as other OIDs next to codeSigning, or alone in
# reject cases.
FFE_EKU = "1.3.6.1.4.1.99999.1.1"
OTHER_PRODUCT_EKU = "1.3.6.1.4.1.99999.1.2"
ANY_EKU = "2.5.29.37.0"
CODE_SIGNING_EKU = "1.3.6.1.5.5.7.3.3"


# ---------------------------------------------------------------------------
# P-256 ECDSA (FIPS 186-4) with RFC 6979 nonces.

CURVE_P = 0xFFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF
CURVE_A = CURVE_P - 3
CURVE_B = 0x5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B
CURVE_N = 0xFFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551
GENERATOR = (0x6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296,
             0x4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5)


def point_add(left, right):
    if left is None:
        return right
    if right is None:
        return left
    if left[0] == right[0] and (left[1] + right[1]) % CURVE_P == 0:
        return None
    if left == right:
        slope = (3 * left[0] * left[0] + CURVE_A) * pow(2 * left[1], -1, CURVE_P)
    else:
        slope = (right[1] - left[1]) * pow(right[0] - left[0], -1, CURVE_P)
    x = (slope * slope - left[0] - right[0]) % CURVE_P
    return x, (slope * (left[0] - x) - left[1]) % CURVE_P


def point_multiply(scalar, point):
    result = None
    while scalar:
        if scalar & 1:
            result = point_add(result, point)
        point = point_add(point, point)
        scalar >>= 1
    return result


def rfc6979_nonce(secret, digest_bytes):
    key_bytes = secret.to_bytes(32, "big")
    message = (int.from_bytes(digest_bytes, "big") % CURVE_N).to_bytes(32, "big")
    v, k = b"\x01" * 32, b"\x00" * 32
    k = hmac.new(k, v + b"\x00" + key_bytes + message, hashlib.sha256).digest()
    v = hmac.new(k, v, hashlib.sha256).digest()
    k = hmac.new(k, v + b"\x01" + key_bytes + message, hashlib.sha256).digest()
    v = hmac.new(k, v, hashlib.sha256).digest()
    while True:
        v = hmac.new(k, v, hashlib.sha256).digest()
        candidate = int.from_bytes(v, "big")
        if 1 <= candidate < CURVE_N:
            return candidate
        k = hmac.new(k, v + b"\x00", hashlib.sha256).digest()
        v = hmac.new(k, v, hashlib.sha256).digest()


def ecdsa_sign(secret, message, high_s=False):
    digest_bytes = hashlib.sha256(message).digest()
    e = int.from_bytes(digest_bytes, "big")
    nonce = rfc6979_nonce(secret, digest_bytes)
    r = point_multiply(nonce, GENERATOR)[0] % CURVE_N
    s = pow(nonce, -1, CURVE_N) * (e + r * secret) % CURVE_N
    assert r and s
    if s > CURVE_N // 2:
        s = CURVE_N - s
    if high_s:
        # The same signature with s replaced by n - s. ECDSA accepts both forms,
        # and the edge signer emits the high-S form about half of the time.
        s = CURVE_N - s
    return sequence(integer(r), integer(s))


def ecdsa_verify(public, message, signature):
    """Self-check only: the separate CI verifier uses OpenSSL instead."""
    fields = children(signature)
    r, s = (int.from_bytes(value[2:], "big") for value in fields)
    point = (int.from_bytes(public[1:33], "big"), int.from_bytes(public[33:], "big"))
    e = int.from_bytes(hashlib.sha256(message).digest(), "big")
    w = pow(s, -1, CURVE_N)
    total = point_add(point_multiply(e * w % CURVE_N, GENERATOR), point_multiply(r * w % CURVE_N, point))
    return total is not None and total[0] % CURVE_N == r


class Key:
    """Synthetic P-256 key derived from a fixed public label."""

    def __init__(self, label):
        seed = hashlib.sha256(b"ffe response-signing v1 synthetic key/" + label.encode()).digest()
        self.secret = int.from_bytes(seed, "big") % (CURVE_N - 1) + 1
        x, y = point_multiply(self.secret, GENERATOR)
        self.public = b"\x04" + x.to_bytes(32, "big") + y.to_bytes(32, "big")
        self.identifier = hashlib.sha1(self.public).digest()

    def sign(self, message, high_s=False):
        return ecdsa_sign(self.secret, message, high_s)

    def pkcs8(self):
        ec_private_key = sequence(integer(1), octet(self.secret.to_bytes(32, "big")),
                                  tlv(0xA1, bitstring(self.public)))
        return sequence(integer(0), sequence(oid("1.2.840.10045.2.1"), oid("1.2.840.10045.3.1.7")),
                        octet(ec_private_key))


# ---------------------------------------------------------------------------
# DER encoding.


def tlv(tag, content):
    size = len(content)
    if size < 128:
        length = bytes([size])
    else:
        raw = size.to_bytes((size.bit_length() + 7) // 8, "big")
        length = bytes([0x80 | len(raw)]) + raw
    return bytes([tag]) + length + content


def sequence(*items):
    return tlv(0x30, b"".join(items))


def integer(value):
    assert value >= 0
    raw = value.to_bytes(value.bit_length() // 8 + 1, "big")
    return tlv(0x02, raw)


def oid(dotted):
    parts = [int(part) for part in dotted.split(".")]
    body = bytearray([40 * parts[0] + parts[1]])
    for part in parts[2:]:
        chunk = [part & 0x7F]
        part >>= 7
        while part:
            chunk.append(0x80 | (part & 0x7F))
            part >>= 7
        body.extend(reversed(chunk))
    return tlv(0x06, bytes(body))


def octet(value):
    return tlv(0x04, value)


def bitstring(value):
    return tlv(0x03, b"\x00" + value)


def utf8_name(common_name):
    return sequence(tlv(0x31, sequence(oid("2.5.4.3"), tlv(0x0C, common_name.encode()))))


def der_time(text):
    seconds = timestamp(text)
    year = int(text[:4])
    compact = text.replace("-", "").replace(":", "").replace("T", "")
    if 1950 <= year < 2050:
        return tlv(0x17, (compact[2:] + "Z").encode()), seconds
    return tlv(0x18, (compact + "Z").encode()), seconds


def timestamp(text):
    return calendar.timegm((int(text[:4]), int(text[5:7]), int(text[8:10]),
                            int(text[11:13]), int(text[14:16]), int(text[17:19])))


def children(data):
    """Split one DER value into its raw child values (for generated input only)."""
    def bounds(offset):
        length = data[offset + 1]
        start = offset + 2
        if length & 0x80:
            count = length & 0x7F
            length = int.from_bytes(data[start:start + count], "big")
            start += count
        return start, start + length
    start, end = bounds(0)
    result = []
    while start < end:
        _, next_offset = bounds(start)
        result.append(data[start:next_offset])
        start = next_offset
    return result


# ---------------------------------------------------------------------------
# Certificates.

ALGORITHM = sequence(oid("1.2.840.10045.4.3.2"))
BASIC_CONSTRAINTS = oid("2.5.29.19")
KEY_USAGE = oid("2.5.29.15")
EXTENDED_KEY_USAGE = oid("2.5.29.37")
SUBJECT_KEY_ID = oid("2.5.29.14")
AUTHORITY_KEY_ID = oid("2.5.29.35")
LEAF_KEY_USAGE = b"\x03\x02\x07\x80"  # digitalSignature
CA_KEY_USAGE = b"\x03\x02\x01\x06"  # keyCertSign and cRLSign


def extension(identifier, value, critical=False):
    return sequence(identifier, b"\x01\x01\xff" if critical else b"", octet(value))


def ca_basic_constraints(path_length=None):
    return sequence(b"\x01\x01\xff", b"" if path_length is None else integer(path_length))


def eku_value(purposes):
    return sequence(*[oid(purpose) for purpose in purposes])


class Node:
    """One certificate with its subject key and encoded subject name."""

    def __init__(self, key, name, der, not_before, not_after):
        self.key, self.name, self.der = key, name, der
        self.not_before, self.not_after = not_before, not_after


def issue(label, subject_key, subject_name, issuer_key, issuer_name, not_before, not_after, extensions):
    serial_seed = bytearray(hashlib.sha256(b"serial/" + label.encode()).digest()[:16])
    serial_seed[0] = 0x40 | (serial_seed[0] & 0x3F)
    start, start_seconds = der_time(not_before)
    end, end_seconds = der_time(not_after)
    spki = sequence(sequence(oid("1.2.840.10045.2.1"), oid("1.2.840.10045.3.1.7")),
                    bitstring(subject_key.public))
    tbs = sequence(tlv(0xA0, integer(2)), integer(int.from_bytes(serial_seed, "big")), ALGORITHM,
                   issuer_name, sequence(start, end), subject_name, spki,
                   tlv(0xA3, sequence(*extensions)))
    der = sequence(tbs, ALGORITHM, bitstring(issuer_key.sign(tbs)))
    return Node(subject_key, subject_name, der, start_seconds, end_seconds)


def make_root(label, common_name, key=None, path_length=None, purposes=None,
              not_before="2026-09-11T00:00:00", not_after="2036-09-08T03:18:08", subject_id=True, authority=True):
    """subject_id and authority add the SKI and the AKI."""
    key = key or Key(label)
    name = utf8_name(common_name)
    extensions = [extension(BASIC_CONSTRAINTS, ca_basic_constraints(path_length), True),
                  extension(KEY_USAGE, CA_KEY_USAGE, True)]
    if subject_id:
        extensions.append(extension(SUBJECT_KEY_ID, octet(key.identifier)))
    if authority:
        extensions.append(extension(AUTHORITY_KEY_ID, sequence(tlv(0x80, key.identifier))))
    if purposes is not None:
        extensions.append(extension(EXTENDED_KEY_USAGE, eku_value(purposes)))
    return issue(label, key, name, key, name, not_before, not_after, extensions)


def make_ca(label, common_name, parent, not_before, not_after, path_length=0, purposes=None,
            key=None, basic=None, usage=CA_KEY_USAGE, extra=(), subject_id=None, authority=None):
    """subject_id and authority replace the SKI and the AKI keyIdentifier. b"" leaves the extension out."""
    key = key or Key(label)
    basic = ca_basic_constraints(path_length) if basic is None else basic
    subject_id = key.identifier if subject_id is None else subject_id
    authority = parent.key.identifier if authority is None else authority
    extensions = [extension(BASIC_CONSTRAINTS, basic, True), extension(KEY_USAGE, usage, True)]
    if subject_id:
        extensions.append(extension(SUBJECT_KEY_ID, octet(subject_id)))
    if authority:
        extensions.append(extension(AUTHORITY_KEY_ID, sequence(tlv(0x80, authority))))
    if purposes is not None:
        extensions.append(extension(EXTENDED_KEY_USAGE, eku_value(purposes)))
    extensions.extend(extra)
    return issue(label, key, utf8_name(common_name), parent.key, parent.name, not_before, not_after, extensions)


def site_san():
    """The leaf SAN DNS:ff-cdn.datad0g.com, not critical."""
    return extension(oid("2.5.29.17"), sequence(tlv(0x82, b"ff-cdn.datad0g.com")))


def make_leaf(label, parent, not_before="2026-10-27T00:00:00", not_after="2026-10-30T00:00:00",
              purposes=(CODE_SIGNING_EKU,), key=None, basic=b"\x30\x00", usage=LEAF_KEY_USAGE,
              authority=None, issuer_name=None, extra=(), common_name="Synthetic Assignment Leaf", san=True,
              subject_id=None):
    """A leaf in the v1 profile. san adds the SAN DNS:ff-cdn.datad0g.com (the RC site host).

    subject_id and authority replace the SKI and the AKI keyIdentifier. b"" leaves the extension out.
    """
    key = key or Key(label)
    authority = parent.key.identifier if authority is None else authority
    subject_id = key.identifier if subject_id is None else subject_id
    extensions = [extension(BASIC_CONSTRAINTS, basic, True), extension(KEY_USAGE, usage, True)]
    if subject_id:
        extensions.append(extension(SUBJECT_KEY_ID, octet(subject_id)))
    if authority:
        extensions.append(extension(AUTHORITY_KEY_ID, sequence(tlv(0x80, authority))))
    if purposes is not None:
        extensions.append(extension(EXTENDED_KEY_USAGE, eku_value(purposes)))
    if san:
        extensions.append(site_san())
    extensions.extend(extra)
    return issue(label, key, utf8_name(common_name), parent.key, issuer_name or parent.name,
                 not_before, not_after, extensions)


SUPPLEMENT_NOW = timestamp("2026-10-30T04:00:00")


def key_ids(key, issuer_key):
    """The SKI of key and the AKI keyIdentifier of issuer_key."""
    return [extension(SUBJECT_KEY_ID, octet(key.identifier)),
            extension(AUTHORITY_KEY_ID, sequence(tlv(0x80, issuer_key.identifier)))]


def small_root(prefix, name):
    """A root with an SKI and an AKI, but without a path length, for the isolated supplements."""
    key = Key(prefix + "-root")
    subject = utf8_name(name)
    return issue(prefix + "-root", key, subject, key, subject, "2026-10-27T04:00:00", "2027-10-30T04:00:00",
                 [extension(BASIC_CONSTRAINTS, ca_basic_constraints(), True),
                  extension(KEY_USAGE, CA_KEY_USAGE, True), extension(SUBJECT_KEY_ID, octet(key.identifier)),
                  extension(AUTHORITY_KEY_ID, sequence(tlv(0x80, key.identifier)))])


def small_ca(label, root, name, basic=None):
    basic = ca_basic_constraints(0) if basic is None else basic
    key = Key(label)
    return issue(label, key, utf8_name(name), root.key, root.name,
                 "2026-10-28T04:00:00", "2026-11-29T04:00:00",
                 [extension(BASIC_CONSTRAINTS, basic, True), extension(KEY_USAGE, CA_KEY_USAGE, True)]
                 + key_ids(key, root.key))


def small_leaf(label, key, parent, name, basic=b"\x30\x00", extra=()):
    return issue(label, key, utf8_name(name), parent.key, parent.name,
                 "2026-10-29T04:00:00", "2026-11-01T04:00:00",
                 [extension(BASIC_CONSTRAINTS, basic, True), extension(KEY_USAGE, LEAF_KEY_USAGE, True),
                  extension(EXTENDED_KEY_USAGE, eku_value([CODE_SIGNING_EKU])), site_san()]
                 + key_ids(key, parent.key) + list(extra))


# ---------------------------------------------------------------------------
# RC certificate profile: root R1 -> S1 (pathLen 1) -> name-constrained A1
# (pathLen 0) -> leaf with SAN and EKU codeSigning. The shape follows the RC
# test chain. The keys are synthetic, as above. They are not the RC keys.

SUBJECT_ALT_NAME = oid("2.5.29.17")
NAME_CONSTRAINTS = oid("2.5.29.30")
RC_SITE = "datad0g.com"
RC_HOST = "ff-cdn." + RC_SITE


def rc_name(*attributes):
    """A name with one RDN for each (OID, text) pair, in order."""
    return sequence(*[tlv(0x31, sequence(oid(identifier), tlv(0x0C, text.encode())))
                      for identifier, text in attributes])


def dns_name(text):
    return tlv(0x82, text.encode())


def san_value(names):
    return sequence(*names)


def name_constraints_value(permitted=(), excluded=()):
    """permitted and excluded are lists of GeneralName DER values."""
    subtrees = b""
    if permitted:
        subtrees += tlv(0xA0, b"".join(sequence(name) for name in permitted))
    if excluded:
        subtrees += tlv(0xA1, b"".join(sequence(name) for name in excluded))
    return sequence(subtrees)


def rc_issue(label, subject_key, subject_name, issuer_key, issuer_name, not_before, not_after,
             extensions, serial_octets=20, validity=None):
    """issue() with an RC-sized serial: 19 or 20 content octets, positive.

    validity, if given, is the raw Validity DER. It replaces the encoding of
    not_before and not_after, which still give the Node times.
    """
    seed = bytearray(hashlib.sha256(b"rc serial/" + label.encode()).digest()[:serial_octets])
    seed[0] = 0x40 | (seed[0] & 0x3F)
    start, start_seconds = der_time(not_before)
    end, end_seconds = der_time(not_after)
    spki = sequence(sequence(oid("1.2.840.10045.2.1"), oid("1.2.840.10045.3.1.7")),
                    bitstring(subject_key.public))
    tbs = sequence(tlv(0xA0, integer(2)), integer(int.from_bytes(seed, "big")), ALGORITHM,
                   issuer_name, validity or sequence(start, end), subject_name, spki,
                   tlv(0xA3, sequence(*extensions)))
    der = sequence(tbs, ALGORITHM, bitstring(issuer_key.sign(tbs)))
    return Node(subject_key, subject_name, der, start_seconds, end_seconds)


def make_rc_root(label="rc-root-r1", not_before="2026-09-11T00:00:00", not_after="2046-09-06T00:00:00",
                 extra=(), key=None, common_name="Synthetic Attestation Root R1", path_length=None, purposes=None,
                 validity=None):
    """Root R1: critical KU and BC (cA TRUE, no pathLen by default), SKI, and an AKI
    equal to its SKI, which libdd-rc requires on every certificate."""
    key = key or Key(label)
    name = rc_name(("2.5.4.3", common_name), ("2.5.4.10", "Synthetic Test"), ("2.5.4.11", "Remote Config"))
    extensions = [extension(SUBJECT_KEY_ID, octet(key.identifier)),
                  extension(AUTHORITY_KEY_ID, sequence(tlv(0x80, key.identifier))),
                  extension(KEY_USAGE, CA_KEY_USAGE, True),
                  extension(BASIC_CONSTRAINTS, ca_basic_constraints(path_length), True)] + list(extra)
    if purposes is not None:
        extensions.append(extension(EXTENDED_KEY_USAGE, eku_value(purposes)))
    return rc_issue(label, key, name, key, name, not_before, not_after, extensions, validity=validity)


def make_rc_ca(label, common_name, parent, not_before, not_after, path_length, constraints=None,
               constraints_critical=True, purposes=None, extra=(), validity=None, key_usage=CA_KEY_USAGE,
               ski_critical=False):
    """S1 (constraints None) or A1 (constraints is a nameConstraints value).

    key_usage replaces the keyUsage value. ski_critical marks the SKI critical.
    """
    key = Key(label)
    extensions = [extension(BASIC_CONSTRAINTS, ca_basic_constraints(path_length), True),
                  extension(KEY_USAGE, key_usage, True),
                  extension(SUBJECT_KEY_ID, octet(key.identifier), ski_critical),
                  extension(AUTHORITY_KEY_ID, sequence(tlv(0x80, parent.key.identifier)))]
    if constraints is not None:
        extensions.append(extension(NAME_CONSTRAINTS, constraints, constraints_critical))
    if purposes is not None:
        extensions.append(extension(EXTENDED_KEY_USAGE, eku_value(purposes)))
    extensions.extend(extra)
    return rc_issue(label, key, rc_name(("2.5.4.3", common_name)), parent.key, parent.name,
                    not_before, not_after, extensions, validity=validity)


def make_rc_leaf(label, parent, not_before="2026-10-27T00:00:00", not_after="2026-10-30T00:00:00",
                 names=(RC_HOST,), san=None, san_critical=False, purposes=(CODE_SIGNING_EKU,),
                 basic=None, basic_critical=True, key=None, extra=(), validity=None, subject=None,
                 key_usage=LEAF_KEY_USAGE, ski_critical=False, aki_critical=False):
    """Leaf: critical KU digitalSignature, EKU, SKI, AKI, SAN. No basicConstraints by default.

    names gives the SAN dNSName entries. san replaces the whole SAN value. basic
    adds a critical basicConstraints value. subject replaces the subject name DER.
    key_usage replaces the keyUsage value. ski_critical and aki_critical mark the
    SKI and the AKI critical.
    """
    key = key or Key(label)
    extensions = [extension(KEY_USAGE, key_usage, True)]
    if purposes is not None:
        extensions.append(extension(EXTENDED_KEY_USAGE, eku_value(purposes)))
    extensions += [extension(SUBJECT_KEY_ID, octet(key.identifier), ski_critical),
                   extension(AUTHORITY_KEY_ID, sequence(tlv(0x80, parent.key.identifier)), aki_critical)]
    value = san if san is not None else (san_value([dns_name(name) for name in names]) if names else None)
    if value is not None:
        extensions.append(extension(SUBJECT_ALT_NAME, value, san_critical))
    if basic is not None:
        extensions.append(extension(BASIC_CONSTRAINTS, basic, basic_critical))
    extensions.extend(extra)
    return rc_issue(label, key, subject or rc_name(("2.5.4.3", RC_HOST)), parent.key, parent.name,
                    not_before, not_after, extensions, serial_octets=19, validity=validity)


def make_rc_chain(prefix="rc", permitted=(RC_HOST,)):
    """The RC base chain: (root, s1, a1, leaf). Validity nests as in the RC chain."""
    root = make_rc_root(prefix + "-root-r1")
    s1 = make_rc_ca(prefix + "-s1", "Synthetic Attestation S1", root,
                    "2026-09-12T00:00:00", "2031-09-11T00:00:00", 1)
    a1 = make_rc_ca(prefix + "-a1", RC_HOST + " Synthetic Attestation A1", s1,
                    "2026-09-13T00:00:00", "2027-09-13T00:00:00", 0,
                    constraints=name_constraints_value([dns_name(name) for name in permitted]))
    leaf = make_rc_leaf(prefix + "-leaf", a1)
    return root, s1, a1, leaf



RC_NOW = timestamp("2026-10-28T00:00:00")


def rc_variants():
    """RC-profile chains for the v1-rc-profile cases.

    Returns name -> (description, root, [intermediates], leaf). Index 0 of the
    intermediates issued the leaf. Each entry changes one thing on the base
    chain. The reference verifier gives the expected result. The base root has an
    SKI and an AKI.
    """
    root, s1, a1, leaf = make_rc_chain()
    nc = name_constraints_value
    host = dns_name(RC_HOST)
    window = ("2026-09-13T00:00:00", "2027-09-13T00:00:00")
    upper = ("2026-09-12T00:00:00", "2031-09-11T00:00:00")
    a1_name = RC_HOST + " Synthetic Attestation A1"

    def a1_with(label, **options):
        return make_rc_ca(label, a1_name, s1, *window, 0, **options)

    out = {"rc_valid": ("The RC base chain: root R1, S1 (pathLen 1), A1 (pathLen 0, critical nameConstraints "
                        "permitted DNS:ff-cdn.datad0g.com), and a leaf with no basicConstraints, EKU codeSigning "
                        "and SAN DNS:ff-cdn.datad0g.com. Two intermediates.", root, [a1, s1], leaf)}

    def add(name, text, chain_root, intermediates, chain_leaf):
        out[name] = (text, chain_root, intermediates, chain_leaf)

    # Chain depth.
    a1_root = make_rc_ca("rc-a1-under-root", a1_name, root, *window, 0, constraints=nc([host]))
    add("rc_one_intermediate", "A1 directly under the root: one intermediate.", root, [a1_root],
        make_rc_leaf("rc-leaf-one", a1_root))
    s0 = make_rc_ca("rc-s0", "Synthetic Attestation S0", root, *upper, 2)
    s1_deep = make_rc_ca("rc-s1-deep", "Synthetic Attestation S1", s0, *upper, 1)
    a1_deep = make_rc_ca("rc-a1-deep", a1_name, s1_deep, *window, 0, constraints=nc([host]))
    add("rc_three_intermediates", "Three intermediates (A1, S1, S0): the most the chain header allows.", root,
        [a1_deep, s1_deep, s0], make_rc_leaf("rc-leaf-deep", a1_deep))
    s00 = make_rc_ca("rc-s00", "Synthetic Attestation S00", root, *upper, 3)
    s0_four = make_rc_ca("rc-s0-four", "Synthetic Attestation S0", s00, *upper, 2)
    s1_four = make_rc_ca("rc-s1-four", "Synthetic Attestation S1", s0_four, *upper, 1)
    a1_four = make_rc_ca("rc-a1-four", a1_name, s1_four, *window, 0, constraints=nc([host]))
    add("rc_four_intermediates", "Four intermediates (the chain header allows up to six).", root,
        [a1_four, s1_four, s0_four, s00], make_rc_leaf("rc-leaf-four", a1_four))
    add("rc_chain_root_issues_leaf", "The pinned root issues the leaf, and the chain header is empty (v1 needs 1 "
        "to 6 intermediates).", root, [], make_rc_leaf("rc-leaf-root-issued", root))
    # nameConstraints on A1.
    for name, text, options in [
        ("rc_nc_not_critical", "The A1 nameConstraints is not critical (RFC 5280 section 4.2.1.10: CAs MUST mark it critical).",
         {"constraints": nc([host]), "constraints_critical": False}),
        ("rc_nc_excluded", "The A1 nameConstraints has permitted DNS:ff-cdn.datad0g.com and excluded "
         "DNS:preview.ff-cdn.datad0g.com.", {"constraints": nc([host], [dns_name("preview." + RC_HOST)])}),
        ("rc_nc_excluded_only", "The A1 nameConstraints has excluded subtrees only.",
         {"constraints": nc([], [dns_name("example.com")])}),
        ("rc_nc_ip_subtree", "The A1 permitted subtree is an iPAddress.", {"constraints": nc([tlv(0x87, bytes(8))])}),
        ("rc_nc_uri_subtree", "The A1 permitted subtree is a uniformResourceIdentifier.",
         {"constraints": nc([tlv(0x86, RC_HOST.encode())])}),
        ("rc_nc_empty", "The A1 nameConstraints is an empty SEQUENCE.", {"constraints": sequence()}),
        ("rc_nc_empty_dns", "The A1 permitted subtree is an empty dNSName.", {"constraints": nc([dns_name("")])}),
        ("rc_nc_leading_dot", "The A1 permitted subtree is DNS:.ff-cdn.datad0g.com (leading dot).",
         {"constraints": nc([dns_name("." + RC_HOST)])}),
        ("rc_nc_wildcard", "The A1 permitted subtree is DNS:*.datad0g.com.",
         {"constraints": nc([dns_name("*." + RC_SITE)])}),
        ("rc_nc_minimum", "The A1 permitted GeneralSubtree has an explicit minimum 0.",
         {"constraints": sequence(tlv(0xA0, sequence(host, tlv(0x80, b"\x00"))))}),
        ("rc_nc_maximum", "The A1 permitted GeneralSubtree has a maximum.",
         {"constraints": sequence(tlv(0xA0, sequence(host, tlv(0x81, b"\x01"))))}),
        ("rc_nc_parent_domain", "The A1 permitted subtree is DNS:datad0g.com. The leaf name is inside it.",
         {"constraints": nc([dns_name(RC_SITE)])}),
        ("rc_nc_two_permitted", "The A1 permitted subtrees are DNS:ff-cdn.datad0g.com and DNS:other.example.",
         {"constraints": nc([host, dns_name("other.example")])}),
        ("rc_nc_uppercase", "The A1 permitted subtree is DNS:FF-CDN.DATAD0G.COM (ASCII case-insensitive match).",
         {"constraints": nc([dns_name(RC_HOST.upper())])}),
        ("rc_nc_other_domain", "The A1 permitted subtree is DNS:ff-cdn.datadoghq.com. The leaf name is outside it.",
         {"constraints": nc([dns_name("ff-cdn.datadoghq.com")])}),
        ("rc_nc_label_suffix", "The A1 permitted subtree is DNS:cdn.datad0g.com. ff-cdn.datad0g.com ends with the "
         "text but not with a label boundary, so it is outside.", {"constraints": nc([dns_name("cdn." + RC_SITE)])}),
        ("rc_nc_absent", "A1 has no nameConstraints. The leaf SAN still equals the site host.", {}),
    ]:
        issuer = a1_with("rc-a1-" + name, **options)
        add(name, text, root, [issuer, s1], make_rc_leaf("rc-leaf-" + name, issuer))
    # nameConstraints on S1 too: every permitted subtree in the chain applies.
    for name, text, subtree in [
        ("rc_nc_s1_disjoint", "S1 permits DNS:other.example and A1 permits DNS:ff-cdn.datad0g.com. The leaf name is "
         "outside the S1 subtree.", "other.example"),
        ("rc_nc_s1_parent", "S1 permits DNS:datad0g.com and A1 permits DNS:ff-cdn.datad0g.com.", RC_SITE),
    ]:
        upper_ca = make_rc_ca("rc-s1-" + name, "Synthetic Attestation S1", root, *upper, 1,
                              constraints=nc([dns_name(subtree)]))
        lower_ca = make_rc_ca("rc-a1-" + name, a1_name, upper_ca, *window, 0, constraints=nc([host]))
        add(name, text, root, [lower_ca, upper_ca], make_rc_leaf("rc-leaf-" + name, lower_ca))
    # nameConstraints on the root and on the leaf.
    root_nc = make_rc_root("rc-root-nc", extra=[extension(NAME_CONSTRAINTS, nc([host]), True)])
    s1_r = make_rc_ca("rc-s1-root-nc", "Synthetic Attestation S1", root_nc, *upper, 1)
    a1_r = make_rc_ca("rc-a1-root-nc", a1_name, s1_r, *window, 0, constraints=nc([host]))
    add("rc_nc_on_root", "The pinned root has a critical nameConstraints.", root_nc, [a1_r, s1_r],
        make_rc_leaf("rc-leaf-root-nc", a1_r))
    add("rc_nc_on_leaf", "The leaf has a critical nameConstraints.", root, [a1, s1],
        make_rc_leaf("rc-leaf-nc", a1, extra=[extension(NAME_CONSTRAINTS, nc([host]), True)]))
    # Leaf SAN and the site host.
    for name, text, options in [
        ("rc_san_missing", "The leaf has no subjectAltName.", {"names": ()}),
        ("rc_san_request_host", "The leaf SAN is DNS:preview.ff-cdn.datad0g.com, the staging request host. It is "
         "inside the A1 subtree, but the expected host is ff-cdn. + site, not the request host.",
         {"names": ("preview." + RC_HOST,)}),
        ("rc_san_other_site", "The leaf SAN is DNS:ff-cdn.datadoghq.com, the host of another site.",
         {"names": ("ff-cdn.datadoghq.com",)}),
        ("rc_san_uppercase", "The leaf SAN is DNS:FF-CDN.DATAD0G.COM (ASCII case-insensitive match).",
         {"names": (RC_HOST.upper(),)}),
        ("rc_san_critical", "The leaf subjectAltName is critical.", {"san_critical": True}),
        ("rc_san_host_and_request_host", "The leaf SAN has DNS:ff-cdn.datad0g.com and "
         "DNS:preview.ff-cdn.datad0g.com. Both are inside the A1 subtree.",
         {"names": (RC_HOST, "preview." + RC_HOST)}),
        ("rc_san_host_and_outside", "The leaf SAN has DNS:ff-cdn.datad0g.com and DNS:other.example. "
         "other.example is outside the A1 subtree.", {"names": (RC_HOST, "other.example")}),
        ("rc_san_ip_entry", "The leaf SAN has DNS:ff-cdn.datad0g.com and an iPAddress.",
         {"san": san_value([host, tlv(0x87, bytes(4))])}),
        ("rc_san_uri_entry", "The leaf SAN has DNS:ff-cdn.datad0g.com and a URI.",
         {"san": san_value([host, tlv(0x86, b"https://ff-cdn.datad0g.com/")])}),
        ("rc_san_empty", "The leaf subjectAltName is an empty SEQUENCE.", {"san": sequence()}),
        ("rc_san_empty_dns", "The leaf SAN has DNS:ff-cdn.datad0g.com and an empty dNSName.",
         {"san": san_value([host, dns_name("")])}),
        ("rc_san_wildcard", "The leaf SAN is DNS:*.datad0g.com.", {"names": ("*." + RC_SITE,)}),
        ("rc_san_trailing_dot", "The leaf SAN is DNS:ff-cdn.datad0g.com. (trailing dot).",
         {"names": (RC_HOST + ".",)}),
    ]:
        add(name, text, root, [a1, s1], make_rc_leaf("rc-leaf-" + name, a1, **options))
    # The site host without nameConstraints in the chain.
    a1_free = a1_with("rc-a1-free")
    add("rc_san_request_host_no_nc", "No nameConstraints in the chain, and the leaf SAN is "
        "DNS:preview.ff-cdn.datad0g.com.", root, [a1_free, s1],
        make_rc_leaf("rc-leaf-free-preview", a1_free, names=("preview." + RC_HOST,)))
    add("rc_san_wildcard_no_nc", "No nameConstraints in the chain, and the leaf SAN is DNS:*.datad0g.com only. "
        "The site host needs an exact SAN entry.", root, [a1_free, s1],
        make_rc_leaf("rc-leaf-free-wildcard", a1_free, names=("*." + RC_SITE,)))
    add("rc_san_wildcard_and_host_no_nc", "No nameConstraints in the chain, and the leaf SAN is DNS:ff-cdn.datad0g.com "
        "and DNS:*.datad0g.com.", root, [a1_free, s1],
        make_rc_leaf("rc-leaf-free-wildcard-and-host", a1_free, names=(RC_HOST, "*." + RC_SITE)))
    # Leaf basicConstraints and EKU.
    for name, text, options in [
        ("rc_leaf_bc_critical", "The leaf has a critical basicConstraints with cA FALSE.", {"basic": sequence()}),
        ("rc_leaf_bc_not_critical", "The leaf has a basicConstraints with cA FALSE that is not critical.",
         {"basic": sequence(), "basic_critical": False}),
        ("rc_leaf_bc_ca", "The leaf basicConstraints has cA TRUE.", {"basic": ca_basic_constraints()}),
        ("rc_leaf_bc_path_length", "The leaf basicConstraints has cA FALSE (default) and a pathLen 0.",
         {"basic": sequence(integer(0))}),
        ("rc_leaf_eku_ffe", "The leaf EKU is the FFE OID only.", {"purposes": (FFE_EKU,)}),
        ("rc_leaf_eku_code_signing_and_ffe", "The leaf EKU is codeSigning and the FFE OID.",
         {"purposes": (CODE_SIGNING_EKU, FFE_EKU)}),
        ("rc_leaf_eku_code_signing_and_server_auth", "The leaf EKU is codeSigning and serverAuth. The leaf EKU "
         "contains codeSigning, and other OIDs are allowed.", {"purposes": (CODE_SIGNING_EKU, "1.3.6.1.5.5.7.3.1")}),
        ("rc_leaf_eku_server_auth", "The leaf EKU is serverAuth only.", {"purposes": ("1.3.6.1.5.5.7.3.1",)}),
        ("rc_leaf_eku_any", "The leaf EKU is codeSigning and anyExtendedKeyUsage.",
         {"purposes": (CODE_SIGNING_EKU, ANY_EKU)}),
        ("rc_leaf_eku_any_only", "The leaf EKU is anyExtendedKeyUsage only.", {"purposes": (ANY_EKU,)}),
        ("rc_leaf_eku_missing", "The leaf has no EKU.", {"purposes": None}),
    ]:
        add(name, text, root, [a1, s1], make_rc_leaf("rc-leaf-" + name, a1, **options))
    # Issuer EKU on A1.
    for name, text, purposes in [
        ("rc_issuer_eku_code_signing", "A1 has EKU codeSigning.", (CODE_SIGNING_EKU,)),
        ("rc_issuer_eku_ffe", "A1 has EKU FFE.", (FFE_EKU,)),
        ("rc_issuer_eku_any", "A1 has EKU anyExtendedKeyUsage.", (ANY_EKU,)),
        ("rc_issuer_eku_code_signing_and_ffe", "A1 has EKU codeSigning and FFE.", (CODE_SIGNING_EKU, FFE_EKU)),
        ("rc_issuer_eku_code_signing_and_any", "A1 has EKU codeSigning and anyExtendedKeyUsage.",
         (CODE_SIGNING_EKU, ANY_EKU)),
        ("rc_issuer_eku_server_auth", "A1 has EKU serverAuth only.", ("1.3.6.1.5.5.7.3.1",)),
    ]:
        issuer = a1_with("rc-a1-" + name, constraints=nc([host]), purposes=purposes)
        add(name, text, root, [issuer, s1], make_rc_leaf("rc-leaf-" + name, issuer))

    def chain_with(prefix, root_options=None, s1_options=None, a1_options=None, leaf_options=None):
        """The base chain with new certificates from the first changed one down to the leaf."""
        chain_root = make_rc_root(prefix + "-root", **root_options) if root_options is not None else root
        changed = root_options is not None
        chain_s1 = s1
        if changed or s1_options is not None:
            chain_s1 = make_rc_ca(prefix + "-s1", "Synthetic Attestation S1", chain_root, *upper, 1,
                                  **(s1_options or {}))
            changed = True
        chain_a1 = a1
        if changed or a1_options is not None:
            chain_a1 = make_rc_ca(prefix + "-a1", a1_name, chain_s1, *window, 0,
                                  **{"constraints": nc([host]), **(a1_options or {})})
            changed = True
        chain_leaf = leaf
        if changed or leaf_options is not None:
            chain_leaf = make_rc_leaf(prefix + "-leaf", chain_a1, **(leaf_options or {}))
        return chain_root, [chain_a1, chain_s1], chain_leaf

    def add_chain(name, text, **options):
        add(name, text, *chain_with(name.replace("_", "-"), **options))

    def long_name(total, suffix):
        """A name of `total` bytes: labels of at most 63 bytes, then suffix."""
        labels, size = [], len(suffix)
        while size < total:
            labels.append("a" * min(63, total - size - 1))
            size += len(labels[-1]) + 1
        return ".".join(labels + [suffix])

    # DNS name syntax in the leaf SAN (RFC 5280 section 4.2.1.6). The first entry is
    # the site host. The second entry ends with `.ff-cdn.datad0g.com` where it can, so
    # only the name syntax rejects it.
    for name, text, second in [
        ("rc_san_leading_dot", "The second leaf SAN entry is .ff-cdn.datad0g.com (leading dot).", "." + RC_HOST),
        ("rc_san_empty_label", "The second leaf SAN entry is ff-cdn..datad0g.com (empty label).",
         "ff-cdn.." + RC_SITE),
        ("rc_san_empty_label_in_subtree", "The second leaf SAN entry is a..ff-cdn.datad0g.com (empty label).",
         "a.." + RC_HOST),
        ("rc_san_second_trailing_dot", "The second leaf SAN entry is preview.ff-cdn.datad0g.com. (trailing dot).",
         "preview." + RC_HOST + "."),
        ("rc_san_space", "The second leaf SAN entry is a b.ff-cdn.datad0g.com (space).", "a b." + RC_HOST),
        ("rc_san_underscore", "The second leaf SAN entry is a_b.ff-cdn.datad0g.com (underscore). webpki allows "
         "`_`, but the preferred name syntax does not.", "a_b." + RC_HOST),
        ("rc_san_non_ascii", "The second leaf SAN entry is \u00e9.ff-cdn.datad0g.com in UTF-8 (bytes above 0x7F).",
         "\u00e9." + RC_HOST),
        ("rc_san_hyphen_first", "The second leaf SAN entry is -a.ff-cdn.datad0g.com (label starts with a hyphen).",
         "-a." + RC_HOST),
        ("rc_san_hyphen_last", "The second leaf SAN entry is a-.ff-cdn.datad0g.com (label ends with a hyphen).",
         "a-." + RC_HOST),
        ("rc_san_wildcard_in_subtree", "The second leaf SAN entry is *.ff-cdn.datad0g.com (wildcard).",
         "*." + RC_HOST),
        ("rc_san_label_63", "The second leaf SAN entry has a 63-byte first label.", "a" * 63 + "." + RC_HOST),
        ("rc_san_label_64", "The second leaf SAN entry has a 64-byte first label.", "a" * 64 + "." + RC_HOST),
        ("rc_san_name_253", "The second leaf SAN entry has 253 bytes.", long_name(253, RC_HOST)),
        ("rc_san_name_254", "The second leaf SAN entry has 254 bytes.", long_name(254, RC_HOST)),
        ("rc_san_digits_and_hyphen", "The second leaf SAN entry is 1.a-b.ff-cdn.datad0g.com (digit label, inner "
         "hyphen).", "1.a-b." + RC_HOST),
    ]:
        add_chain(name, text, leaf_options={"names": (RC_HOST, second)})
    # DNS name syntax in a permitted subtree. The first subtree is the site host, so
    # the union permits the leaf without the second subtree.
    for name, text, second in [
        ("rc_nc_empty_label", "A1 permits DNS:ff-cdn.datad0g.com and DNS:ff-cdn..datad0g.com (empty label).",
         "ff-cdn.." + RC_SITE),
        ("rc_nc_trailing_dot", "A1 permits DNS:ff-cdn.datad0g.com and DNS:ff-cdn.datad0g.com. (trailing dot).",
         RC_HOST + "."),
        ("rc_nc_second_leading_dot", "A1 permits DNS:ff-cdn.datad0g.com and DNS:.datad0g.com (leading dot).",
         "." + RC_SITE),
        ("rc_nc_space", "A1 permits DNS:ff-cdn.datad0g.com and DNS:ff cdn.datad0g.com (space).", "ff cdn." + RC_SITE),
        ("rc_nc_underscore", "A1 permits DNS:ff-cdn.datad0g.com and DNS:ff_cdn.datad0g.com (underscore).",
         "ff_cdn." + RC_SITE),
        ("rc_nc_non_ascii", "A1 permits DNS:ff-cdn.datad0g.com and DNS:\u00e9.datad0g.com in UTF-8.",
         "\u00e9." + RC_SITE),
        ("rc_nc_hyphen_first", "A1 permits DNS:ff-cdn.datad0g.com and DNS:-a.datad0g.com.", "-a." + RC_SITE),
        ("rc_nc_hyphen_last", "A1 permits DNS:ff-cdn.datad0g.com and DNS:a-.datad0g.com.", "a-." + RC_SITE),
        ("rc_nc_label_63", "A1 permits DNS:ff-cdn.datad0g.com and a name with a 63-byte first label.",
         "a" * 63 + "." + RC_SITE),
        ("rc_nc_label_64", "A1 permits DNS:ff-cdn.datad0g.com and a name with a 64-byte first label.",
         "a" * 64 + "." + RC_SITE),
        ("rc_nc_name_253", "A1 permits DNS:ff-cdn.datad0g.com and a 253-byte name.", long_name(253, RC_SITE)),
        ("rc_nc_name_254", "A1 permits DNS:ff-cdn.datad0g.com and a 254-byte name.", long_name(254, RC_SITE)),
    ]:
        add_chain(name, text, a1_options={"constraints": nc([host, dns_name(second)])})
    # A SAN on a CA. The RC CAs have none, so an intermediate SAN is a reject. The
    # pinned root is not checked.
    ca_san = lambda critical: [extension(SUBJECT_ALT_NAME, san_value([host]), critical)]
    add_chain("rc_intermediate_san_critical", "A1 has a critical SAN DNS:ff-cdn.datad0g.com.",
              a1_options={"extra": ca_san(True)})
    add_chain("rc_intermediate_san", "A1 has a noncritical SAN DNS:ff-cdn.datad0g.com.",
              a1_options={"extra": ca_san(False)})
    add_chain("rc_upper_intermediate_san_critical", "S1 has a critical SAN DNS:ff-cdn.datad0g.com.",
              s1_options={"extra": ca_san(True)})
    add_chain("rc_root_san_critical", "The pinned root has a critical SAN DNS:ff-cdn.datad0g.com. The profile does "
              "not check the SAN of the pinned root.", root_options={"extra": ca_san(True)})

    # Strict DER for each certificate of the chain. The re-signed forms change the
    # TBS and sign it again, so only the DER rules reject them.
    def header(value):
        first = value[1]
        count = first & 0x7F if first & 0x80 else 0
        return value[:1], value[2:2 + count] if count else bytes([first]), value[2 + count:]

    def nonminimal(value):
        tag, size, body = header(value)
        return tag + bytes([0x80 | (len(size) + 1)]) + b"\x00" + size + body if value[1] & 0x80 \
            else tag + b"\x81" + size + body

    def indefinite(value):
        tag, _, body = header(value)
        return tag + b"\x80" + body + b"\x00\x00"

    def validity_nonminimal(tbs):
        items = children(tbs)
        items[4] = nonminimal(items[4])
        return sequence(*items)

    def mutated(node, der_bytes):
        return Node(node.key, node.name, der_bytes, node.not_before, node.not_after)

    def resigned(node, issuer_key, change):
        tbs = change(children(node.der)[0])
        return mutated(node, sequence(tbs, ALGORITHM, bitstring(issuer_key.sign(tbs))))

    forms = [
        ("trailing_byte", "has a 0x00 byte after the certificate", lambda node, key: mutated(node, node.der + b"\x00")),
        ("outer_length_nonminimal", "has a nonminimal outer length (a leading 0x00 length octet)",
         lambda node, key: mutated(node, nonminimal(node.der))),
        ("outer_length_indefinite", "has an indefinite outer length with end-of-contents octets",
         lambda node, key: mutated(node, indefinite(node.der))),
        ("tbs_length_nonminimal", "has a nonminimal TBS length, signed again",
         lambda node, key: resigned(node, key, nonminimal)),
        ("tbs_length_indefinite", "has an indefinite TBS length, signed again",
         lambda node, key: resigned(node, key, indefinite)),
        ("validity_length_nonminimal", "has a Validity length in the long form (0x81), signed again",
         lambda node, key: resigned(node, key, validity_nonminimal)),
    ]
    for form, text, change in forms:
        add("rc_der_leaf_" + form, "The leaf " + text + ".", root, [a1, s1], change(leaf, a1.key))
        add("rc_der_a1_" + form, "A1 " + text + ".", root, [change(a1, s1.key), s1], leaf)
        add("rc_der_s1_" + form, "S1 " + text + ".", root, [a1, change(s1, root.key)], leaf)
        add("rc_der_root_" + form, "The pinned root " + text + ".", change(root, root.key), [a1, s1], leaf)
    # A sent entry that libdd-rc cannot parse, but that is not on the path.
    unused = make_rc_ca("rc-unused-ca", "Synthetic Attestation U1", root, *upper, 0)
    add("rc_unused_entry_trailing_byte", "The chain holds A1, S1 and an unrelated CA under the root. The unrelated "
        "CA has a 0x00 byte after the certificate.", root, [a1, s1, mutated(unused, unused.der + b"\x00")], leaf)
    add("rc_duplicate_a1_trailing_byte_after", "The chain holds A1, S1, then a copy of A1 with a 0x00 byte after "
        "the certificate.", root, [a1, s1, mutated(a1, a1.der + b"\x00")], leaf)
    no_ski_key = Key("rc-unused-no-ski")
    no_ski = rc_issue("rc-unused-no-ski", no_ski_key, rc_name(("2.5.4.3", "Synthetic Attestation U2")), root.key,
                      root.name, *upper, [extension(BASIC_CONSTRAINTS, ca_basic_constraints(0), True),
                                          extension(KEY_USAGE, CA_KEY_USAGE, True),
                                          extension(AUTHORITY_KEY_ID, sequence(tlv(0x80, root.key.identifier)))])
    add("rc_unused_entry_no_ski", "The chain holds A1, S1 and an unrelated CA under the root. The unrelated CA has "
        "no SKI.", root, [a1, s1, no_ski], leaf)
    long_serial = rc_issue("rc-unused-serial-21", Key("rc-unused-serial-21"),
                           rc_name(("2.5.4.3", "Synthetic Attestation U3")), root.key, root.name, *upper,
                           [extension(BASIC_CONSTRAINTS, ca_basic_constraints(0), True),
                            extension(KEY_USAGE, CA_KEY_USAGE, True),
                            extension(SUBJECT_KEY_ID, octet(Key("rc-unused-serial-21").identifier)),
                            extension(AUTHORITY_KEY_ID, sequence(tlv(0x80, root.key.identifier)))],
                           serial_octets=21)
    add("rc_unused_entry_serial_21_bytes", "The chain holds A1, S1 and an unrelated CA under the root. The serial of "
        "the unrelated CA has 21 content octets.", root, [a1, s1, long_serial], leaf)
    add("rc_unused_entry_tbs_length_nonminimal", "The chain holds A1, S1 and an unrelated CA under the root. The "
        "unrelated CA has a nonminimal TBS length, signed again.", root,
        [a1, s1, resigned(unused, root.key, nonminimal)], leaf)
    duplicate_ku = make_rc_ca("rc-unused-duplicate-ku", "Synthetic Attestation U4", root, *upper, 0,
                              extra=[extension(KEY_USAGE, CA_KEY_USAGE, True)])
    add("rc_unused_entry_duplicate_extension", "The chain holds A1, S1 and an unrelated CA under the root. The "
        "unrelated CA has the key usage extension twice.", root, [a1, s1, duplicate_ku], leaf)
    far_end = make_rc_ca("rc-unused-not-after-9999", "Synthetic Attestation U5", root, *upper, 0,
                         validity=sequence(der_time(upper[0])[0], tlv(0x18, b"99991231235959Z")))
    add("rc_unused_entry_not_after_9999", "The chain holds A1, S1 and an unrelated CA under the root. The "
        "unrelated CA has notAfter GeneralizedTime 99991231235959Z, after the last time that libdd-rc reads.",
        root, [a1, s1, far_end], leaf)
    usage_null_key = Key("rc-unused-key-usage-null")
    usage_null = rc_issue("rc-unused-key-usage-null", usage_null_key, rc_name(("2.5.4.3", "Synthetic Attestation U7")),
                          root.key, root.name, *upper,
                          [extension(BASIC_CONSTRAINTS, ca_basic_constraints(0), True),
                           extension(KEY_USAGE, b"\x05\x00", True),
                           extension(SUBJECT_KEY_ID, octet(usage_null_key.identifier)),
                           extension(AUTHORITY_KEY_ID, sequence(tlv(0x80, root.key.identifier)))])
    add("rc_unused_entry_key_usage_null", "The chain holds A1, S1 and an unrelated CA under the root. The keyUsage "
        "value of the unrelated CA is NULL, not a BIT STRING.", root, [a1, s1, usage_null], leaf)
    # Rules that libdd-rc applies only on the path (webpki): an entry that is not on the path is accepted.
    early_start = make_rc_ca("rc-unused-not-before-1960", "Synthetic Attestation U6", root, *upper, 0,
                             validity=sequence(tlv(0x17, b"600101000000Z"), der_time(upper[1])[0]))
    add("rc_unused_entry_not_before_1960", "The chain holds A1, S1 and an unrelated CA under the root. The "
        "unrelated CA has notBefore UTCTime 600101000000Z (1960, before the Unix epoch).", root,
        [a1, s1, early_start], leaf)
    sha384 = sequence(oid("1.2.840.10045.4.3.3"))
    add("rc_unused_entry_ecdsa_sha384", "The chain holds A1, S1 and an unrelated CA under the root. The unrelated "
        "CA names ecdsa-with-SHA384 as its signature algorithm.", root,
        [a1, s1, mutated(unused, unused.der.replace(ALGORITHM, sha384))], leaf)

    # Time forms in the Validity of each certificate, and a time in an extension.
    def validity(start, end_text):
        return sequence(start, der_time(end_text)[0])

    leaf_end, a1_end, s1_end, root_end = ("2026-10-30T00:00:00", window[1], upper[1], "2046-09-06T00:00:00")
    for form, text, start in [
        ("generalized_1581", "notBefore is GeneralizedTime 15810101000000Z (before 1970)",
         tlv(0x18, b"15810101000000Z")),
        ("utc_no_seconds", "notBefore is UTCTime 2609120000Z (no seconds)", tlv(0x17, b"2609120000Z")),
        ("generalized_fraction", "notBefore is GeneralizedTime 20260912000000.5Z (fraction)",
         tlv(0x18, b"20260912000000.5Z")),
    ]:
        add_chain("rc_time_leaf_" + form, "The leaf " + text + ".",
                  leaf_options={"validity": validity(start, leaf_end)})
        add_chain("rc_time_a1_" + form, "A1 " + text + ".", a1_options={"validity": validity(start, a1_end)})
        add_chain("rc_time_s1_" + form, "S1 " + text + ".", s1_options={"validity": validity(start, s1_end)})
        add_chain("rc_time_root_" + form, "The pinned root " + text + ".",
                  root_options={"validity": validity(start, root_end)})
    for name, text, start in [
        ("rc_time_root_utc_1969", "The pinned root notBefore is UTCTime 691231235959Z (1969, before the Unix "
         "epoch).", tlv(0x17, b"691231235959Z")),
        ("rc_time_root_utc_1970", "The pinned root notBefore is UTCTime 700101000000Z (the Unix epoch).",
         tlv(0x17, b"700101000000Z")),
        ("rc_time_root_generalized_2026", "The pinned root notBefore is GeneralizedTime 20260911000000Z. "
         "RFC 5280 asks for UTCTime before 2050, but webpki and this profile accept both forms.",
         tlv(0x18, b"20260911000000Z")),
    ]:
        add_chain(name, text, root_options={"validity": validity(start, root_end)})
    private = oid("1.3.6.1.4.1.99999.2.1")
    for name, text, value in [
        ("rc_time_in_extension", "The leaf has a noncritical private extension with UTCTime 261028000000Z.",
         tlv(0x17, b"261028000000Z")),
        ("rc_time_in_extension_no_seconds", "The leaf has a noncritical private extension with UTCTime "
         "2610280000Z (no seconds). Every time in a certificate has the strict form.", tlv(0x17, b"2610280000Z")),
        ("rc_time_in_extension_1581", "The leaf has a noncritical private extension with GeneralizedTime "
         "15810101000000Z.", tlv(0x18, b"15810101000000Z")),
    ]:
        add_chain(name, text, leaf_options={"extra": [extension(private, value)]})

    # The 4096-byte limit for each CA, so a client pins the certificate-size code.
    padding = [extension(oid("1.3.6.1.4.1.99999.2.2"), octet(bytes(4100)))]
    add_chain("rc_a1_larger_than_4096_bytes", "A noncritical extension pads A1 past 4096 bytes.",
              a1_options={"extra": padding})
    add_chain("rc_root_larger_than_4096_bytes", "A noncritical extension pads the pinned root past 4096 bytes.",
              root_options={"extra": padding})

    # Forms where libdd-rc follows webpki: encoded defaults, unread values, RDN order,
    # a leaf copy, root extensions, malformed SAN entries, leaf pathLen.
    bad_name = "bad..example"
    for name, text, names in [
        ("rc_san_bad_name_after_host_no_nc", "No nameConstraints in the chain. The leaf SAN has "
         "DNS:ff-cdn.datad0g.com, then DNS:bad..example (an empty label).", (RC_HOST, bad_name)),
        ("rc_san_bad_name_before_host_no_nc", "No nameConstraints in the chain. The leaf SAN has DNS:bad..example "
         "(an empty label), then DNS:ff-cdn.datad0g.com.", (bad_name, RC_HOST)),
    ]:
        add(name, text, root, [a1_free, s1], make_rc_leaf("rc-leaf-" + name, a1_free, names=names))
    add("rc_san_bad_name_after_host", "The leaf SAN has DNS:ff-cdn.datad0g.com, then DNS:bad..example (an empty "
        "label). A1 has a permitted dNSName subtree.", root, [a1, s1],
        make_rc_leaf("rc-leaf-bad-name-nc", a1, names=(RC_HOST, bad_name)))
    false = tlv(0x01, b"\x00")
    private = oid("1.3.6.1.4.1.99999.2.3")
    add_chain("rc_leaf_eku_critical_false", "The leaf EKU extension has an explicit critical BOOLEAN FALSE.",
              leaf_options={"purposes": None, "extra": [
                  sequence(EXTENDED_KEY_USAGE, false, octet(eku_value((CODE_SIGNING_EKU,))))]})
    add_chain("rc_a1_unknown_extension_critical_false", "A1 has a private extension with an explicit critical "
              "BOOLEAN FALSE.", a1_options={"extra": [sequence(private, false, octet(sequence()))]})
    add_chain("rc_leaf_bc_ca_false_explicit", "The leaf basicConstraints is SEQUENCE { BOOLEAN FALSE }: cA FALSE "
              "is encoded, not left out.", leaf_options={"basic": sequence(false)})
    nested = sequence()
    for _ in range(29):
        nested = sequence(nested)
    for name, text, value in [
        ("rc_leaf_unknown_extension_nonminimal_length", "The leaf has a noncritical private extension whose value "
         "is 30 81 00 (a nonminimal length).", b"\x30\x81\x00"),
        ("rc_leaf_unknown_extension_truncated", "The leaf has a noncritical private extension whose value is "
         "30 05 01 (truncated, not DER).", b"\x30\x05\x01"),
        ("rc_leaf_unknown_extension_nested_30", "The leaf has a noncritical private extension whose value is a "
         "SEQUENCE nested 30 levels deep.", nested),
        ("rc_leaf_unknown_extension_600_nulls", "The leaf has a noncritical private extension whose value is a "
         "SEQUENCE of 600 NULLs.", sequence(*[b"\x05\x00"] * 600)),
    ]:
        add_chain(name, text, leaf_options={"extra": [extension(private, value)]})
    attributes = sorted([sequence(oid("2.5.4.3"), tlv(0x0C, RC_HOST.encode())),
                         sequence(oid("2.5.4.10"), tlv(0x0C, b"Synthetic Test"))])
    add_chain("rc_leaf_subject_set_not_sorted", "The leaf subject has one RDN with two attributes (CN and O) whose "
              "SET OF is not in DER order.", leaf_options={"subject": sequence(tlv(0x31, b"".join(attributes[::-1])))})
    add("rc_chain_leaf_copy_first", "The chain header holds a byte-identical copy of the leaf, then A1 and S1.",
        root, [leaf, a1, s1], leaf)
    add("rc_chain_leaf_copy_last", "The chain header holds A1, S1, then a byte-identical copy of the leaf.",
        root, [a1, s1, leaf], leaf)
    add_chain("rc_root_unknown_critical_extension", "The pinned root has a critical private extension. webpki "
              "does not check the extensions of a trust anchor.",
              root_options={"extra": [extension(private, sequence(), True)]})
    add_chain("rc_root_policy_constraints_critical", "The pinned root has a critical policyConstraints. webpki "
              "does not check the extensions of a trust anchor.",
              root_options={"extra": [extension(oid("2.5.29.36"), sequence(tlv(0x80, b"\x00")), True)]})
    add_chain("rc_leaf_bc_path_length_256", "The leaf basicConstraints is SEQUENCE { INTEGER 256 }: a pathLen "
              "above 255.", leaf_options={"basic": sequence(integer(256))})
    add_chain("rc_leaf_bc_path_length_255", "The leaf basicConstraints is SEQUENCE { INTEGER 255 }.",
              leaf_options={"basic": sequence(integer(255))})

    # webpki name constraints for every GeneralName type. The nameConstraints of each
    # CA apply to each SAN entry and to the subject (a directoryName) of every
    # certificate below it.
    blocked = "blocked." + RC_SITE
    wildcard_leaf = {"names": (RC_HOST, "*." + blocked)}

    def ip_san(*addresses):
        return {"san": san_value([host] + [tlv(0x87, bytes(address)) for address in addresses])}

    ten = tlv(0x87, bytes([10, 0, 0, 0, 255, 0, 0, 0]))
    private = tlv(0x87, bytes([192, 168, 0, 0, 255, 255, 0, 0]))
    directory = tlv(0xA4, rc_name(("2.5.4.3", RC_HOST)))
    unknown = tlv(0x89, b"x")
    for name, text, constraints, leaf_options in [
        ("rc_nc_wildcard_san_excluded", "The leaf SAN has DNS:*.blocked.datad0g.com. A1 permits DNS:datad0g.com and "
         "excludes DNS:secret.blocked.datad0g.com, a name that the wildcard covers.",
         nc([dns_name(RC_SITE)], [dns_name("secret." + blocked)]), wildcard_leaf),
        ("rc_nc_wildcard_san_excluded_dotted", "The leaf SAN has DNS:*.blocked.datad0g.com. A1 excludes "
         "DNS:.secret.blocked.datad0g.com (leading dot).",
         nc([dns_name(RC_SITE)], [dns_name(".secret." + blocked)]), wildcard_leaf),
        ("rc_nc_wildcard_san_excluded_deeper", "The leaf SAN has DNS:*.blocked.datad0g.com. A1 excludes "
         "DNS:a.b.blocked.datad0g.com, which the wildcard does not cover.",
         nc([dns_name(RC_SITE)], [dns_name("a.b." + blocked)]), wildcard_leaf),
        ("rc_nc_ip_san_excluded", "The leaf SAN has IP 10.0.0.1. A1 excludes IP 10.0.0.0/8.",
         nc([host], [ten]), ip_san([10, 0, 0, 1])),
        ("rc_nc_ip_san_outside_excluded", "The leaf SAN has IP 11.0.0.1. A1 excludes IP 10.0.0.0/8.",
         nc([host], [ten]), ip_san([11, 0, 0, 1])),
        ("rc_nc_ip_san_outside_permitted", "The leaf SAN has IP 10.0.0.1. A1 permits DNS:ff-cdn.datad0g.com and IP "
         "192.168.0.0/16.", nc([host, private]), ip_san([10, 0, 0, 1])),
        ("rc_nc_ip_san_inside_permitted", "The leaf SAN has IP 192.168.1.1. A1 permits DNS:ff-cdn.datad0g.com and IP "
         "192.168.0.0/16.", nc([host, private]), ip_san([192, 168, 1, 1])),
        ("rc_nc_ip_subtree_bad_mask", "The leaf SAN has IP 10.1.0.1. The A1 excluded IP subtree has the mask "
         "0.255.0.0, which is not contiguous. The address is outside the subtree under a bitwise mask test.",
         nc([host], [tlv(0x87, bytes([10, 0, 0, 0, 0, 255, 0, 0]))]), ip_san([10, 1, 0, 1])),
        ("rc_nc_ip_subtree_bad_length", "The A1 excluded IP subtree has 5 bytes. The leaf SAN has no iPAddress.",
         nc([host], [tlv(0x87, bytes([10, 0, 0, 0, 255]))]), {}),
        ("rc_nc_ipv6_san_ipv4_excluded", "The leaf SAN has IP 2001:db8::1. A1 excludes IP 10.0.0.0/8.",
         nc([host], [ten]), ip_san([0x20, 0x01, 0x0D, 0xB8] + [0] * 11 + [1])),
        ("rc_nc_uri_san_excluded", "The leaf SAN has a URI. A1 excludes a URI subtree.",
         nc([host], [tlv(0x86, b"blocked.example")]),
         {"san": san_value([host, tlv(0x86, b"https://blocked.example/x")])}),
        ("rc_nc_permitted_directory_name", "A1 permits DNS:ff-cdn.datad0g.com and the leaf subject name. A permitted "
         "directoryName subtree has no name.", nc([host, directory]), {}),
        ("rc_nc_excluded_directory_name", "A1 excludes a directoryName subtree. An excluded directoryName subtree has "
         "every name.", nc([host], [tlv(0xA4, rc_name(("2.5.4.3", "Other")))]), {}),
        ("rc_nc_rfc822_san_rfc822_subtree", "The leaf SAN has an rfc822Name. A1 excludes an rfc822Name subtree, a "
         "type that webpki does not support.", nc([host], [tlv(0x81, b"y.example")]),
         {"san": san_value([host, tlv(0x81, b"a@x.example")])}),
        ("rc_san_rfc822_entry", "The leaf SAN has DNS:ff-cdn.datad0g.com and an rfc822Name. A1 has dNSName "
         "subtrees only.", nc([host]), {"san": san_value([host, tlv(0x81, b"a@x.example")])}),
        ("rc_san_unknown_tag", "The leaf SAN has DNS:ff-cdn.datad0g.com and an entry with the unknown tag 0x89.",
         nc([host]), {"san": san_value([host, unknown])}),
        ("rc_san_unknown_tag_after_host_no_nc", "A1 has no nameConstraints. The leaf SAN has DNS:ff-cdn.datad0g.com, "
         "then an entry with the unknown tag 0x89.", None, {"san": san_value([host, unknown])}),
        ("rc_san_unknown_tag_before_host_no_nc", "A1 has no nameConstraints. The leaf SAN has an entry with the "
         "unknown tag 0x89, then DNS:ff-cdn.datad0g.com.", None, {"san": san_value([unknown, host])}),
        ("rc_nc_unknown_base_tag", "The A1 permitted subtrees have DNS:ff-cdn.datad0g.com and a base with the unknown "
         "tag 0x89.", nc([host, unknown]), {}),
        ("rc_nc_two_permitted_fields", "The A1 nameConstraints has two [0] permittedSubtrees fields: "
         "DNS:other.example, then DNS:ff-cdn.datad0g.com.",
         sequence(tlv(0xA0, sequence(dns_name("other.example"))), tlv(0xA0, sequence(host))), {}),
        ("rc_nc_two_permitted_fields_host_first", "The A1 nameConstraints has two [0] permittedSubtrees fields: "
         "DNS:ff-cdn.datad0g.com, then DNS:other.example.",
         sequence(tlv(0xA0, sequence(host)), tlv(0xA0, sequence(dns_name("other.example")))), {}),
        ("rc_nc_excluded_before_permitted", "The A1 nameConstraints has [1] excludedSubtrees before [0] "
         "permittedSubtrees.", sequence(tlv(0xA1, sequence(dns_name("blocked.example"))), tlv(0xA0, sequence(host))),
         {}),
        ("rc_nc_empty_permitted_field", "The A1 nameConstraints has an empty [0] permittedSubtrees field and "
         "excludes DNS:blocked.example.", sequence(tlv(0xA0, b""), tlv(0xA1, sequence(dns_name("blocked.example")))),
         {}),
        ("rc_san_numeric_tld_excluded_only", "The leaf SAN has DNS:ff-cdn.datad0g.com and DNS:a.123 (a last label of "
         "digits only). A1 has excluded subtrees only.", nc([], [dns_name("blocked.example")]),
         {"names": (RC_HOST, "a.123")}),
        ("rc_san_wildcard_one_label_excluded_only", "The leaf SAN has DNS:ff-cdn.datad0g.com and DNS:*.com (one "
         "label after the wildcard). A1 has excluded subtrees only.", nc([], [dns_name("blocked.example")]),
         {"names": (RC_HOST, "*.com")}),
        ("rc_nc_numeric_tld", "The A1 permitted subtrees are DNS:ff-cdn.datad0g.com and DNS:123 (digits only).",
         nc([host, dns_name("123")]), {}),
    ]:
        issuer = a1_with("rc-a1-" + name, constraints=constraints)
        add(name, text, root, [issuer, s1], make_rc_leaf("rc-leaf-" + name, issuer, **leaf_options))
    add_chain("rc_nc_on_leaf_excludes_host", "The leaf has a critical nameConstraints that excludes "
              "DNS:ff-cdn.datad0g.com. libdd-rc does not apply the nameConstraints of the leaf.",
              leaf_options={"extra": [extension(NAME_CONSTRAINTS, nc([], [host]), True)]})
    # The nameConstraints of the root and of S1 apply to the intermediates below them.
    ca_san_of = lambda text: [extension(SUBJECT_ALT_NAME, san_value([dns_name(text)]))]
    for name, text, root_constraints, a1_san in [
        ("rc_nc_root_permitted_a1_san_outside", "The pinned root permits DNS:datad0g.com. The A1 SAN is "
         "DNS:evil.example.", nc([dns_name(RC_SITE)]), "evil.example"),
        ("rc_nc_root_permitted_a1_san_inside", "The pinned root permits DNS:datad0g.com. The A1 SAN is "
         "DNS:ca.datad0g.com.", nc([dns_name(RC_SITE)]), "ca." + RC_SITE),
        ("rc_nc_root_excluded_a1_san", "The pinned root excludes DNS:evil.example. The A1 SAN is DNS:evil.example.",
         nc([], [dns_name("evil.example")]), "evil.example"),
        ("rc_nc_root_excluded_directory_name", "The pinned root excludes a directoryName subtree.",
         nc([], [tlv(0xA4, rc_name(("2.5.4.3", "Other")))]), None),
    ]:
        add_chain(name, text, root_options={"extra": [extension(NAME_CONSTRAINTS, root_constraints, True)]},
                  a1_options={"extra": ca_san_of(a1_san) if a1_san else []})
    add_chain("rc_intermediate_san_malformed_no_nc_above", "The A1 SAN is DNS:-bad-.example. No CA above A1 has "
              "nameConstraints.", a1_options={"extra": ca_san_of("-bad-.example")})
    add_chain("rc_intermediate_san_not_sequence", "The A1 SAN value is an OCTET STRING, not a SEQUENCE.",
              a1_options={"extra": [extension(SUBJECT_ALT_NAME, octet(b"x"))]})
    for name, text, a1_san in [
        ("rc_nc_s1_permitted_a1_san_outside", "S1 permits DNS:datad0g.com. The A1 SAN is DNS:evil.example.",
         "evil.example"),
        ("rc_nc_s1_permitted_a1_san_inside", "S1 permits DNS:datad0g.com. The A1 SAN is DNS:ca.datad0g.com.",
         "ca." + RC_SITE),
    ]:
        add_chain(name, text, s1_options={"constraints": nc([dns_name(RC_SITE)])},
                  a1_options={"extra": ca_san_of(a1_san)})

    # The value type and the critical flag of each extension that webpki reads.
    crl_points = oid("2.5.29.31")
    timestamps = oid("1.3.6.1.4.1.11129.2.4.2")
    null = b"\x05\x00"
    for name, text, options in [
        ("rc_leaf_ski_critical", "The leaf subjectKeyIdentifier is critical.", {"ski_critical": True}),
        ("rc_leaf_aki_critical", "The leaf authorityKeyIdentifier is critical.", {"aki_critical": True}),
        ("rc_leaf_key_usage_null", "The leaf keyUsage value is NULL, not a BIT STRING.", {"key_usage": null}),
        ("rc_leaf_crldp_null", "The leaf cRLDistributionPoints value is NULL, not a SEQUENCE.",
         {"extra": [extension(crl_points, null)]}),
        ("rc_leaf_crldp_critical", "The leaf has a critical cRLDistributionPoints.",
         {"extra": [extension(crl_points, sequence(sequence(tlv(0xA0, tlv(0xA0, tlv(0x86, b"http://crl.example/x"))))),
                              True)]}),
        ("rc_leaf_sct_critical", "The leaf has a critical signed certificate timestamp list.",
         {"extra": [extension(timestamps, octet(b"\x00\x00"), True)]}),
        ("rc_leaf_sct_not_octet_string", "The leaf signed certificate timestamp list value is a SEQUENCE, not an "
         "OCTET STRING.", {"extra": [extension(timestamps, sequence())]}),
    ]:
        add_chain(name, text, leaf_options=options)
    add_chain("rc_a1_key_usage_null", "The A1 keyUsage value is NULL, not a BIT STRING.",
              a1_options={"key_usage": null})
    add_chain("rc_a1_crldp_null", "The A1 cRLDistributionPoints value is NULL, not a SEQUENCE.",
              a1_options={"extra": [extension(crl_points, null)]})
    # libdd-rc caches each certificate that it can parse, and a later one replaces an
    # earlier one with the same SKI. webpki then rejects the later one on the path.
    a1_ski_critical = make_rc_ca("rc-a1", a1_name, s1, *window, 0, constraints=nc([host]), ski_critical=True)
    add("rc_chain_same_ski_later_ski_critical", "The chain header holds A1, a second A1 with the same key and a "
        "critical SKI, then S1.", root, [a1, a1_ski_critical, s1], leaf)
    a1_parts = children(a1.der)
    a1_sha384 = mutated(a1, sequence(a1_parts[0], sequence(oid("1.2.840.10045.4.3.3")), a1_parts[2]))
    add("rc_chain_same_ski_later_algorithm_mismatch", "The chain header holds A1, a copy of A1 whose outer "
        "signatureAlgorithm is ecdsa-with-SHA384, then S1.", root, [a1, a1_sha384, s1], leaf)
    # Arms of the malformed-name gate and the path length cap above 255 on S1.
    host_and_bad = (RC_HOST, bad_name)
    excl_a1 = a1_with("rc-a1-excl", constraints=nc([], [dns_name("example.com")]))
    add("rc_san_bad_name_excluded_only", "A1 nameConstraints has an excluded dNSName subtree only. The leaf SAN has "
        "DNS:ff-cdn.datad0g.com and DNS:bad..example.", root, [excl_a1, s1],
        make_rc_leaf("rc-leaf-bad-excl", excl_a1, names=host_and_bad))
    ip_a1 = a1_with("rc-a1-ipnc", constraints=nc([tlv(0x87, bytes(8))]))
    add("rc_san_bad_name_ip_subtree_only", "A1 nameConstraints has an iPAddress subtree only. The leaf SAN has "
        "DNS:ff-cdn.datad0g.com and DNS:bad..example.", root, [ip_a1, s1],
        make_rc_leaf("rc-leaf-bad-ip", ip_a1, names=host_and_bad))
    root_n = make_rc_root("rc-root-badnc", extra=[extension(NAME_CONSTRAINTS, nc([dns_name(RC_SITE)]), True)])
    s1_n = make_rc_ca("rc-s1-badrootnc", "Synthetic Attestation S1", root_n, *upper, 1)
    a1_n = make_rc_ca("rc-a1-badrootnc", a1_name, s1_n, *window, 0)
    add("rc_san_bad_name_nc_on_root", "The pinned root has a permitted dNSName subtree. The leaf SAN has the host and "
        "DNS:bad..example.", root_n, [a1_n, s1_n], make_rc_leaf("rc-leaf-bad-rootnc", a1_n, names=host_and_bad))
    s1_nc = make_rc_ca("rc-s1-badnc", "Synthetic Attestation S1", root, *upper, 1, constraints=nc([dns_name(RC_SITE)]))
    a1_under = make_rc_ca("rc-a1-under-s1nc", a1_name, s1_nc, *window, 0)
    add("rc_san_bad_name_nc_on_s1_only", "S1 has a permitted dNSName subtree and A1 has none. The leaf SAN has the host "
        "and DNS:bad..example.", root, [a1_under, s1_nc], make_rc_leaf("rc-leaf-bad-s1nc", a1_under, names=host_and_bad))
    add("rc_san_bad_name_only", "No nameConstraints. The leaf SAN is DNS:bad..example only.", root, [a1_free, s1],
        make_rc_leaf("rc-leaf-badonly", a1_free, names=(bad_name,)))
    s1_256 = make_rc_ca("rc-s1-256", "Synthetic Attestation S1", root, *upper, 256)
    a1_256 = make_rc_ca("rc-a1-256", a1_name, s1_256, *window, 0, constraints=nc([host]))
    add("rc_s1_path_length_256", "S1 basicConstraints pathLen is 256 (above 255).", root, [a1_256, s1_256],
        make_rc_leaf("rc-leaf-s1-256", a1_256))
    # libdd-rc does not read inside an otherName or a directoryName (webpki).
    other_name = tlv(0xA0, oid("1.3.6.1.4.1.99999.3.1") + tlv(0xA0, b"\x02\x02\x00\x01"))
    add("rc_san_othername_integer_nonminimal", "The leaf SAN has DNS:ff-cdn.datad0g.com and an otherName whose "
        "value is INTEGER 00 01 (a redundant leading octet).", root, [a1, s1],
        make_rc_leaf("rc-leaf-othername-integer", a1, san=sequence(other_name, host)))
    a1_other = a1_with("rc-a1-othername-integer", constraints=nc([host, other_name]))
    add("rc_nc_othername_integer_nonminimal", "A1 nameConstraints has the host and an otherName subtree whose value "
        "is INTEGER 00 01 (a redundant leading octet).", root, [a1_other, s1],
        make_rc_leaf("rc-leaf-nc-othername-integer", a1_other))
    attr_a = sequence(oid("2.5.4.3"), tlv(0x0C, b"a"))
    attr_b = sequence(oid("2.5.4.10"), tlv(0x0C, b"b"))
    unsorted_dir = tlv(0xA4, sequence(tlv(0x31, attr_b + attr_a)))
    add("rc_san_directory_set_unsorted", "The leaf SAN has DNS:ff-cdn.datad0g.com and a directoryName with one RDN "
        "whose two attributes are not in DER SET OF order.", root, [a1, s1],
        make_rc_leaf("rc-leaf-directory-unsorted", a1, san=sequence(unsorted_dir, host)))
    other_set = tlv(0xA0, oid("1.3.6.1.4.1.99999.3.1") + tlv(0xA0, tlv(0x31, attr_b + attr_a)))
    a1_set = a1_with("rc-a1-othername-set", constraints=nc([host, other_set]))
    add("rc_nc_othername_set_unsorted", "A1 nameConstraints has the host and an otherName subtree whose value is a "
        "SET OF with two items that are not in DER order.", root, [a1_set, s1],
        make_rc_leaf("rc-leaf-nc-othername-set", a1_set))
    # webpki checks only the outer SEQUENCE of a cRLDistributionPoints value.
    add("rc_leaf_crl_points_inner_ber", "The leaf has a noncritical cRLDistributionPoints whose value is a SEQUENCE "
        "that holds a SEQUENCE with a nonminimal length (30 03 30 81 00).", root, [a1, s1],
        make_rc_leaf("rc-leaf-crl-points-inner-ber", a1, extra=[extension(oid("2.5.29.31"), b"\x30\x03\x30\x81\x00")]))
    return out


if __name__ == "__main__":
    # `python3 v1_certificates.py rc-profile GROUP_FILE`: rewrite the cases of the
    # v1-rc-profile group. `ci/feature-flags-v1-reference/run.py write` then fills
    # in `expected`. ECDSA nonces are deterministic (RFC 6979), so a rerun writes the same bytes.
    import base64
    import json
    import sys
    assert len(sys.argv) == 3 and sys.argv[1] == "rc-profile", "usage: v1_certificates.py rc-profile GROUP_FILE"
    encode = lambda value: base64.b64encode(value).decode()
    path = sys.argv[2]
    with open(path) as source:
        group = json.load(source)
    group["cases"] = [{"name": case_name, "description": text, "now": RC_NOW, "created": RC_NOW, "expires": RC_NOW,
                       "site": "datad0g.com", "root_b64": encode(chain_root.der),
                       "intermediates_b64": [encode(item.der) for item in intermediates],
                       "leaf_b64": encode(chain_leaf.der), "expected": {"feature-flags-v1": None}}
                      for case_name, (text, chain_root, intermediates, chain_leaf) in rc_variants().items()]
    with open(path, "w") as out:
        out.write(json.dumps(group, indent=2, sort_keys=True, ensure_ascii=False) + "\n")
