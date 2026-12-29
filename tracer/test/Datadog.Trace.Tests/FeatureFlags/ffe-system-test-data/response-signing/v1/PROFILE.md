# Response signing v1: an RFC 9421 profile (draft)

Status: draft for a prototype.

## Names

- This profile is response signing **v1**. It is the only response-signing protocol.
- It replaces an earlier, unreleased custom-transcript design, whose corpus is
  removed. The chain, certificate and time rules of that design continue here,
  with the RC certificate profile. See "Chain and certificate rules".
- The `tag` is `datadog.feature-flags.precomputed-assignments.v1`. The label is `feature-flags`.

v1 carries the security properties of the custom-transcript design in the
standard format of [RFC 9421 HTTP Message Signatures](https://www.rfc-editor.org/rfc/rfc9421).
The edge signs each assignment response. The signature also covers the request
that the SDK sent. The time rules and the client state (high-water mark and leaf
floor) do not change from the custom-transcript design. The X.509 chain rules add
the RC certificate profile (see "Chain and certificate rules").

## Sources of truth

- **Chain layer: libdd-rc.** Remote Config issues the intermediates and
  validates chains with libdd-rc, so libdd-rc decides every chain and
  certificate verdict. The feature-flags-v1 chain corpus
  (`../rc-detached/feature-flags-v1/`) and the v1 response cases that reach rule
  8 take their chain verdicts from libdd-rc, and the Kotlin, Swift and
  TypeScript verifiers follow the corpus. The SDKs do not embed
  libdd-rc. A chain rule that libdd-rc gets wrong is fixed in libdd-rc; the
  corpus and then the SDKs follow when the libdd-rc pin moves.
- **SDK-only chain rules.** The SDKs add six rules on top of libdd-rc:
  - Every certificate signature on the path is ECDSA P-256 with SHA-256.
  - The leaf lasts at most 120 days and 5 minutes.
  - The proof carries at most 6 chain entries of at most 4096 bytes each.
  - The chain header holds at least 1 entry. An empty chain header is rejected
    (`chain-count`), also when the pinned root issued the leaf. libdd-rc accepts
    a path with no intermediate.
  - One leaf SAN dNSName equals the expected host exactly. A wildcard entry, for
    example `*.datad0g.com`, does not match it (`leaf-site-host`). libdd-rc
    accepts a wildcard that matches the host (webpki
    `verify_is_valid_for_subject_name`).
  - Every chain entry has a strict DER certificate structure, also an entry
    that is not on the path. libdd-rc reads strict DER only on the path
    (webpki).

  No other chain rule differs from libdd-rc.
- **Message layer: this profile.** The RFC 9421 rules (the nonce, the body
  digests, low-s, the proof window, the proof times against the leaf validity
  and the covered components) are owned here. For them, this profile and the v1
  corpus are canonical, and libdd-rc is not consulted.
- CI checks the chain layer: `.github/workflows/chain-conformance.yml` runs
  libdd-rc main (`TrustStore::verify`, the verifier that Remote Config uses) and
  the three verifiers on every feature-flags-v1 chain case. The libdd-rc job
  also runs the chain of each v1 response case that reaches rule 8. It fails on any
  difference that is not in `ci/conformance/libdd-rc-known-differences.json`
  with the listed libdd-rc result. That list has the SDK-only rules, the
  message-layer cases, the libdd-rc bugs that have an open fix, and dated
  exceptions. The libdd-rc pin is in `ci/conformance/libdd-rc-main/Cargo.toml`
  and the SDK branches in `ci/conformance/pins.json`.

## What changes from the custom-transcript design

| Custom-transcript design | v1 |
| --- | --- |
| Custom binary transcript with `lp()` fields | RFC 9421 signature base (text lines) |
| Domain `datadog.feature-flags.precomputed-assignments.v1\0` (binary transcript) | `tag="datadog.feature-flags.precomputed-assignments.v1"` |
| Request headers `x-datadog-feature-flags-signature-version`, `x-datadog-feature-flags-request-nonce`, capability `response-signing-v1` | Request header `Accept-Signature` (RFC 9421 section 5.1) with the nonce |
| Proof headers `signature`, `issued-at`, `expires-at`, `certificate-id` | `Signature-Input` and `Signature`, with `created`, `expires`, `keyid` and `nonce` |
| Signed header lists (`x-datadog-feature-flags-signed-headers`, `x-datadog-feature-flags-signed-response-headers`) | The covered component list in `Signature-Input`, checked by the verifier rules below |
| DER ECDSA signature, high-s accepted | `ecdsa-p256-sha256`: raw `r \|\| s`, 64 bytes (RFC 9421 section 3.3.4), low-s only |
| `SHA256(request body)`, `SHA256(response body)` in the transcript | Digest headers, covered as components (see "Body digests") |

These headers do not change: `x-datadog-feature-flags-signing-certificate` (leaf
DER, standard base64), `x-datadog-feature-flags-signing-chain` (1 to 6
intermediates) and `x-datadog-feature-flags-minimum-leaf-not-before`.

## Request

An SDK that wants a signed response sends:

```
Accept-Signature: feature-flags=("@status" "content-type" "x-datadog-feature-flags-content-digest" "x-datadog-feature-flags-signing-certificate" "x-datadog-feature-flags-signing-chain" "@method";req "@authority";req "@path";req "@query";req "content-digest";req "dd-client-token";req);nonce="<nonce>";tag="datadog.feature-flags.precomputed-assignments.v1";alg="ecdsa-p256-sha256"
Content-Digest: sha-256=:<base64 SHA-256 of the request body>:
```

- The label is `feature-flags`. A response signature with another label is not a v1 proof.
- `<nonce>` is 32 lowercase hex digits from a CSPRNG (16 bytes). It is a new value for each request.
- The list in `Accept-Signature` is exactly the required set (rule 1), each component once, with no extra components. The edge adds the other components that rule 3 needs.
- `Accept-Signature` has exactly one member, label `feature-flags`. Its parameters are exactly `nonce`, `tag` and `alg`, each once, and all three are required. `tag` and `alg` have the profile values. Any other parameter, including `created`, `expires` and `keyid`, means the edge does not sign.
- The edge returns the response unsigned in two cases, and logs them differently:
  - `Accept-Signature` cannot be parsed as RFC 8941, or has no `feature-flags` member with the v1 `tag`. The request shows no v1 intent. The edge sends no skip header.
  - The `feature-flags` member has the v1 `tag`, but breaks another rule here: a bad nonce, `alg` or parameter, a duplicate component, a second `feature-flags` member, or a component outside the allowed set. This is a v1 `invalid_request`.
  In both cases a `required` SDK rejects the unsigned response.
- Some staging-only headers are deliberately unbound. See "Unbound staging headers".
- The edge never emits `x-datadog-feature-flags-minimum-leaf-not-before` in this prototype. It covers `dd-flag-selection-ignored` every time it emits it.
- The SDK sends `Content-Digest` over the exact request body bytes that it sends. The SDK does not compress the request body.
- The request is a POST to an `https` URL with a host, without user info and without a fragment. Its body is at most 1 MiB (1048576 bytes). The verifier rejects any other request copy of the SDK (`request-shape`) before it checks `Accept-Signature`.

## Response

```
Signature-Input: feature-flags=("@status" "content-type" ... "dd-client-token";req);created=1796140000;expires=1796140300;nonce="<nonce>";keyid="<leaf SHA-256, 64 lowercase hex>";alg="ecdsa-p256-sha256";tag="datadog.feature-flags.precomputed-assignments.v1"
Signature: feature-flags=:<base64 of r || s, low-s>:
x-datadog-feature-flags-content-digest: sha-256=:<base64 SHA-256 of the decoded response body>:
x-datadog-feature-flags-signing-certificate: <leaf DER, base64>
x-datadog-feature-flags-signing-chain: <int[0]>,<int[1]>
```

`keyid` is the SHA-256 of the leaf DER, in lowercase hex. It replaces the
custom-transcript design `certificate-id` header.

## Byte Sequences

Every RFC 8941 Byte Sequence in this profile is canonical standard base64 with
padding. This applies to the `Signature` member and to the `sha-256` member of
both digest headers.

- The length of the base64 text is a multiple of 4. Missing `=` padding causes a reject.
- The pad bits are zero. A last base64 character with a non-zero pad bit causes a reject.
- So the text is exactly the base64 encoding of the decoded bytes.

RFC 8941 section 4.2.7 lets a parser accept missing padding and non-zero pad
bits. This profile does not. A lenient decoder gives one byte value for several
texts, so the profile closes that gap.

## Body digests

RFC 9530 `Content-Digest` is over the content as sent, after content coding
(gzip, br). iOS `URLSession`, Android OkHttp and browser `fetch` decode the
content before the SDK sees it. So the SDK cannot compute the RFC 9530 value of a
compressed response.

Both digest headers are an RFC 8941 Dictionary with exactly one member, `sha-256`.
Its value is a canonical Byte Sequence of exactly 32 bytes. The `sha-256` member
has no parameters. Any other member or form causes a reject.

- **Response:** the edge sends `x-datadog-feature-flags-content-digest`. It has the
  RFC 9530 syntax (`sha-256=:...:`), but it is over the application bytes after
  content decoding. This is the same body rule as the custom-transcript design. The verifier computes the
  digest of the bytes it got, and compares it with the header before it builds
  the signature base.
- **Request:** the SDK sends a standard `Content-Digest`, because it does not
  compress the request body. The edge must check that `Content-Digest` matches
  the request body that it received. If it does not match, the edge must not
  sign. The edge also refuses to sign when the `sha-256` member has a parameter,
  or when its Byte Sequence is not canonical. Without this check, a MITM could change the request body and keep the
  header, and the edge would sign a response for a different request.

## Verifier rules

The verifier builds the signature base from its own copy of the request and from
the response it received. It never uses a base that the server sends.

1. **Required set.** The required set is the component list in the "Request"
   section above. It is fixed by this profile. An SDK must send that full list in
   `Accept-Signature`, and the verifier rejects a configuration that sends less
   (`accept-signature`). `Signature-Input` label `feature-flags` must cover every component
   of the required set, in any order. The verifier checks against the profile
   list, not only against the list that it sent.
2. **Allowed set.** Every covered component must be in this list. Any other
   component causes a reject.
   - Request (`;req`): `@method`, `@authority`, `@path`, `@query`, `content-digest`,
     `dd-client-token`, `authorization`, `content-type`, `dd-application-id`,
     `dd-assignment-token`, `dd-service`, `x-rkyv`, `x-dd-feature-flags-capabilities`.
   - Response: `@status`, `content-type`, `x-datadog-feature-flags-content-digest`,
     `x-datadog-feature-flags-signing-certificate`, `x-datadog-feature-flags-signing-chain`,
     `x-datadog-feature-flags-minimum-leaf-not-before`, `dd-flag-selection-ignored`.
3. **Bind what you sent.** For each request header in the allowed set that the SDK
   sent, the signature must cover it with `;req`. A response that does not cover
   one causes a reject. This blocks a MITM that strips or adds a request header
   in flight. It also binds `dd-assignment-token` and `dd-service` (red-team gap D2).
4. **Bind what you act on.** The SDK acts on `dd-flag-selection-ignored` and
   `x-datadog-feature-flags-minimum-leaf-not-before` only when the signature covers
   them.
5. **Single values only.** A covered header that has more than one field line, or
   a value with a character outside printable ASCII (0x20 to 0x7E), causes a reject.
   The SDK rejects a comma in a covered request header that it set, except in
   `x-dd-feature-flags-capabilities`. The SDK also rejects a comma in a covered
   response header value, except in `x-datadog-feature-flags-signing-chain`. So a
   stack that joins two field lines into one value fails as `invalid-proof`, not
   as `invalid-signature`, on every platform.
   Some HTTP stacks (browser `fetch` `Headers`, iOS `HTTPURLResponse`) join
   repeated field lines with `, ` (or `,` for an iOS `URLRequest`) before the SDK
   sees them. So for cases with repeated field lines, in a request or a response,
   and for cases with a comma in a proof header (`Signature-Input`, `Signature`, a
   digest or the certificate), or `, ` in the chain (the chain separates its
   entries with `,` and no space), the corpus `sdk_reason` is normative and
   the rule code is informative. A verifier must reject these cases, but it can
   report a different rule code. A repeated `x-dd-feature-flags-capabilities`
   request line cannot be detected on every platform, because that value can hold
   commas. This is not a gap: the SDK sets that header itself, and a line that a
   MITM adds changes the value that the edge signs, so the signature fails.
6. **Parameters.** `alg` must be `ecdsa-p256-sha256`. `tag` must be
   `datadog.feature-flags.precomputed-assignments.v1`. `nonce` must equal the nonce
   that the SDK sent. `keyid` must equal the SHA-256 of the leaf DER. `created`
   and `expires` must be present. No other signature parameter is allowed, and an
   unknown one causes a reject. Each parameter appears at most once. The
   `Signature` member has no parameters. A component parameter other than `req`
   causes a reject. `;req` and `;req=?1` have the same parsed value (Boolean true),
   so both are accepted.
7. **One signature.** The response must have exactly one `Signature-Input` label
   `feature-flags` and one `Signature` label `feature-flags`. Other labels are ignored. A second `feature-flags`
   member causes a reject, in the same field line or in another one. RFC 8941
   keeps the last value of a duplicate key, so the SDK must use a parser that
   reports duplicate dictionary keys and duplicate parameter keys. A proof header
   (certificate, chain or content digest) with an empty value counts as absent
   (`missing-proof`).
8. **Chain.** The rules in "Chain and certificate rules" apply to the leaf and
   the intermediates, under the pinned root.
9. **Time.** `created <= now + 30`, `now < expires`, `created < expires`,
   `expires - created <= 300`, and the certificate windows in "Chain and
   certificate rules".
10. **Client state.** The SDK keeps two values, each starting at 0 and raised
    only by a response that passes every check:
    - The high-water mark: the largest `created` of an accepted response. A
      response with `created` lower than the mark causes a reject. A response
      with `created` equal to the mark is accepted, because the edge can sign
      several responses in the same second.
    - The leaf floor: the largest covered
      `x-datadog-feature-flags-minimum-leaf-not-before` of an accepted response.
      A response is checked against the larger of the stored floor and its own
      covered value. A leaf with `notBefore` lower than that causes a reject. A
      leaf whose `notBefore` equals it is accepted.

    A covered leaf floor is Unix seconds: 1 to 16 decimal digits, no leading zero
    (except `0` itself), at most 2^53 - 1. Any other covered value causes a reject
    (`minimum-leaf-not-before-syntax`). The expiry rule below also applies. Each
    v1 corpus case is one response on its own, so the corpus tests the floor
    syntax but not the stored values.
11. **Signature.** Verify `ecdsa-p256-sha256` over the signature base with the leaf
    key. A signature that is not 64 bytes causes a reject. The signature must be
    low-s: `s <= n / 2`, where `n` is the P-256 group order. A high-s signature
    causes a reject (`signature-high-s`), also when it is otherwise valid. This is
    a change from the custom-transcript design, which accepts high-s.
12. **Body.** The SDK parses the same bytes that it hashed, and only after all
    checks pass. A response body larger than 2 MiB (2097152 bytes) after content
    decoding causes a reject (`response-too-large`) before the verifier reads the
    proof.

### Expiry of verified flags (client state)

This rule applies to an SDK in `required` mode.

- `expireVerifiedFlags: true` tells the SDK to serve the default values when the
  proof of the last verified response expires (`now >= expires`). The SDK
  continues to do this until a new verified response arrives.
- A response that fails verification never resets this state. Only a new
  verified response does.

`maxStaleAge` is not part of this profile. It is a setting of the local flags
cache, outside response signing. A customer can set it, and it applies in all
signing modes, also when signing is off. When it is not set, there is no limit.
The corpus has no case for it.

## Chain and certificate rules

These rules describe what libdd-rc (and the webpki crate that it calls) accepts,
plus the SDK-only rules of "Sources of truth". The libdd-rc job checks them on
every chain case. The rule codes are in `README.md`, and
"Check order" below gives the order. The test chains have the RC shape: root R1,
S1 (pathLen 1), A1 (pathLen 0, critical nameConstraints) and a leaf with no
basicConstraints, EKU codeSigning and a SAN.

- `x-datadog-feature-flags-signing-chain` holds 1 to 6 intermediate certificates
  (SDK-only rule, see "Sources of truth"). In a v1 response, an empty header
  value is `missing-proof` (response rule 7). In the chain-only corpus, a chain
  with no entries is `chain-count`, also when the pinned root issued the leaf.
  Each entry is canonical standard base64 DER of at most 4096 bytes. A `,`
  without spaces separates the entries.
- Every chain entry, also an entry that is not on the path, must pass the read
  that libdd-rc applies to a sent certificate. libdd-rc reads every sent
  certificate before it builds the path, and one read error rejects the whole
  cert push (rc-x509-client `DeferredVerifierState::add_certs`). The read checks
  strict DER of the certificate structure (not of the extension values), each
  extension at most once, a keyUsage, if present, that is a
  BIT STRING, and a GeneralizedTime notAfter of at most 9999-12-30T22:00:00Z
  (`certificate-encoding`), then a serial of 1 to 20 content octets
  (`certificate-serial`). An entry that is not on the path also needs an SKI and
  an AKI keyIdentifier of 16 to 64 bytes (`key-identifier`). Strict DER for an
  entry that is not on the path is an SDK-only rule (see "Sources of truth").
  The read does not apply the **Time** rule, the ECDSA P-256 with SHA-256 rule
  or the fixed TBS fields (so an issuerUniqueID is accepted there). As in
  libdd-rc, these rules apply only to the path.
- The path is built as libdd-rc builds it. Each entry goes into a set keyed by
  its SKI; a later entry replaces an earlier one with the same SKI. From the
  leaf, the path follows each AKI to the entry with that SKI, until an AKI is the
  SKI of the pinned root. So the order of the entries does not matter, and a
  copy of the pinned root is not used. The other rules below apply only to the
  path, except the read in the bullet above and the leaf SKI rule (no other
  entry has the leaf SKI), which apply to every entry. The path has at most 6
  intermediates (libdd-rc `MAX_INTERMEDIATES`).
- `x-datadog-feature-flags-signing-certificate` is the leaf, canonical standard
  base64 DER of at most 4096 bytes.
- Each issuer signature in the chain verifies with the key of the next
  certificate. Each issuer name equals the subject of the next certificate.
- **Key identifiers** (`key-identifier`), as in libdd-rc: the leaf and each
  intermediate have a subject key identifier (SKI) and an authority key
  identifier (AKI) with a keyIdentifier. The pinned root has an SKI and an AKI
  too, as libdd-rc requires (the RC roots R1 and R2 have both). Each SKI and each AKI keyIdentifier has 16
  to 64 bytes. As libdd-rc (x509-parser) reads it, the AKI value is a SEQUENCE
  whose first item is the [0] keyIdentifier. A verifier ignores what follows it
  (authorityCertIssuer, authorityCertSerialNumber, other bytes) and applies no
  DER rule to it. The AKI of the leaf and of each
  intermediate equals the SKI of its issuer. No other certificate in the chain
  has the leaf SKI, because libdd-rc selects the leaf by its SKI. A chain entry
  that is a byte-identical copy of the leaf is accepted: libdd-rc caches it as
  the leaf. A copy of the leaf counts as one of the 1 to 6 entries, not as an
  intermediate.
- DER is strict, for each certificate: the leaf, each intermediate and the pinned
  root. A nonminimal length, an indefinite length and a byte after the
  certificate cause a reject. An INTEGER must be in the shortest form only in
  basicConstraints (a nonminimal pathLen causes a reject, as in webpki). As in
  libdd-rc, an INTEGER with a redundant leading octet is accepted in the serial,
  in a name attribute, in an extension that libdd-rc does not read, and inside
  a SAN entry or a nameConstraints base that webpki does not read (for example
  an otherName). As in webpki, a SET OF can be in any order in a name RDN and
  inside a SAN entry or a nameConstraints base. Also as in webpki, an encoded
  critical FALSE or cA FALSE is accepted, although DER leaves out a default
  value.
- The value of an extension that libdd-rc does not know is not read. Any bytes
  are accepted there, also bytes that are not DER.
- **Value types:** as in webpki and x509-parser, a keyUsage value is a BIT
  STRING, a cRLDistributionPoints value is one SEQUENCE (webpki checks only its
  outer header, so the bytes inside have no DER rule), the SAN of an
  intermediate or the pinned root is a SEQUENCE, the nameConstraints of the
  leaf is a SEQUENCE, and a signed certificate timestamp list
  (`1.3.6.1.4.1.11129.2.4.2`) is an OCTET STRING (`certificate-encoding`).
- **Time:** in the Validity of the leaf and of each intermediate, every UTCTime
  is `YYMMDDHHMMSSZ` and every GeneralizedTime is `YYYYMMDDHHMMSSZ`, and a time
  before 1970 causes a reject, as in webpki (`certificate-encoding`). notBefore
  can equal notAfter. The time form inside an extension value and the Validity of
  the pinned root are not checked.
- A certificate has each extension at most once. In the leaf and each
  intermediate, policy mappings, policy constraints and inhibitAnyPolicy cause a
  reject when they are critical, and are ignored otherwise. webpki accepts these
  extensions when they are critical: keyUsage, subjectAltName,
  basicConstraints, nameConstraints, cRLDistributionPoints, the EKU and the
  signed certificate timestamp list. Another critical extension causes a
  reject, also a critical SKI or AKI (`critical-extension`). webpki does not
  check the extensions of the pinned root (a trust anchor), so these rules do
  not apply to it.
- **Name constraints** (`name-constraints`): libdd-rc applies the
  nameConstraints of each intermediate and of the pinned root, critical or not,
  and ignores those of the leaf. The value has `[0]` permittedSubtrees at most
  once and first, `[1]` excludedSubtrees at most once, and nothing else. A
  subtree with a minimum or a maximum causes a reject. A subtree base is a
  dNSName, an iPAddress, a directoryName, a URI, or an otherName, rfc822Name,
  x400Address, ediPartyName or registeredID. A base with another tag causes a
  reject. A dNSName subtree is a valid DNS name (see "DNS names"), an empty name
  (every name), or a name that starts with a dot (the names below it).
- **DNS names:** a dNSName in a subtree or in the leaf SAN has at most 253 ASCII
  bytes and labels of 1 to 63 letters, digits, hyphens and `_`, separated by
  dots, with no hyphen first or last in a label. So an empty label
  (`ff-cdn..datad0g.com`), a trailing dot, a space and a byte above 0x7F make a
  name malformed. A last label of digits only (`a.123`) also makes a name
  malformed. A malformed subtree causes a reject. For a malformed leaf SAN
  entry, see "Leaf SAN". A leaf SAN entry can start with a `*` label followed by
  two or more labels; a subtree cannot.
- **Leaf:** if it has basicConstraints, cA is FALSE. The extension can be
  critical or not. A pathLen above 255 causes a reject (see "Path length"). The
  keyUsage of the leaf is not checked. If the leaf has an extended key usage
  (EKU), it contains codeSigning
  (`1.3.6.1.5.5.7.3.3`), as libdd-rc and webpki `required_if_present(codeSigning)`
  check it. A leaf without an EKU is accepted. Other OIDs are allowed next to
  codeSigning. An EKU without codeSigning causes a reject, also
  anyExtendedKeyUsage (`2.5.29.37.0`) alone: webpki does not treat
  anyExtendedKeyUsage as a wildcard.
  `not_after - not_before <= 10368300` (120 days and 5 minutes). The limit was
  72 hours and 5 minutes. It is 120 days until the leaf rotator ships, so that one
  leaf lasts through that work. A stolen leaf private key lets its holder sign
  otherwise valid proofs that an SDK trusting the leaf's chain accepts while the
  time is before that leaf's `notAfter`, at most 120 days and 5 minutes after
  its `notBefore`: v1 has no revocation, and the edge does not emit
  `minimum-leaf-not-before`. CRL revocation and the leaf floor are planned to
  bound that window.
- **Leaf SAN** (`leaf-san`): the leaf has a subjectAltName, critical or not,
  with one or more entries. Entries of another name type are allowed and not
  read. webpki skips a malformed dNSName entry (see "DNS names"), except when a
  CA on the path or the pinned root has a dNSName subtree, permitted or
  excluded. Then a malformed entry causes a reject (`leaf-san`). A skipped entry
  is not the site host and is not matched against the subtrees.
- The SAN of an intermediate and of the pinned root has no other rule, but the
  nameConstraints of a CA above an intermediate apply to its SAN.
- **Name constraint match** (`name-constraints-permitted`): as in webpki, the
  nameConstraints of each intermediate and of the pinned root apply to each
  certificate below it on the path: the leaf and each lower intermediate. They
  apply to each SAN entry and to the subject, a directoryName. A SAN entry with
  an unknown tag causes a reject. A subtree constrains only the names of its own
  type:
  - A name of a type is inside one of the permitted subtrees of that type, if
    there are any, and inside none of the excluded subtrees of that type.
  - dNSName: a name is inside a subtree when it equals it or ends with `.` and
    the subtree, ASCII case-insensitive. A subtree that starts with a dot has
    only the names below it. A wildcard name `*.x` is inside a permitted subtree
    only when every name that it covers is inside it. It is inside an excluded
    subtree when one name that it covers is inside it (CVE-2025-61727).
  - iPAddress: a 4-byte address and an 8-byte subtree (or 16 and 32 bytes)
    match when the address is in the range. An address of the other family is
    not in the range. A mask that is not contiguous, or another length, causes a
    reject when an iPAddress is compared with it.
  - directoryName and URI: a permitted subtree has no name, and an excluded
    subtree has every name.
  - otherName, rfc822Name, x400Address, ediPartyName and registeredID: a
    subtree of the same type causes a reject.
- **Site host** (`leaf-site-host`): one leaf SAN dNSName entry equals the
  expected host, ASCII case-insensitive. The entries are read in order until
  that one, and an entry with an unknown tag before it causes a reject. A
  wildcard entry does not match the host (SDK-only rule, see "Sources of
  truth"). Other entries are allowed when they are inside the permitted
  subtrees. See "Expected host".
- **Intermediate `i`:** basicConstraints with cA TRUE, critical or not. A path
  length, if present, is from `i` to 255. The keyUsage, if present, is a BIT
  STRING (the read); its bits are not checked. The EKU is
  absent, or it contains codeSigning, as for the leaf. Other OIDs can be in it too.
  anyExtendedKeyUsage alone causes a reject.
- **Pinned root:** its EKU, basicConstraints and path length are not checked, as
  in webpki for a trust anchor.
- **Path length:** a pathLenConstraint above 255 causes a reject, because webpki
  reads it as one octet. This applies to the leaf and to each intermediate.
- **Time:** for the leaf and each intermediate: `not_before <= now <= not_after`
  (RFC 5280 section 4.1.2.5 includes notAfter). For the leaf and each
  intermediate, `not_before <= created` and `expires <= not_after` (message
  layer).
- **Serial** (`certificate-serial`): the serial of the leaf, each intermediate
  and the pinned root is an INTEGER with 1 to 20 content octets. A serial of 0, a
  negative serial and a serial with a redundant leading octet (`0001`) are
  accepted, as in libdd-rc. A positive 20-byte value whose DER has 21 octets (a leading
  0x00) causes a reject.
- The signer credential has `intermediates_der_base64`, an array of 1 to 6
  strings. A credential with the removed
  `intermediate_der_base64` field fails to parse, and the signer does not sign.

### Check order

When a chain breaks more than one rule, the first failed check gives the rule
code. `ci/response_signing_certificates.py` `validate_chain` is the reference.
The chain-only reference (`ci/feature-flags-v1-reference/run.py`) and
`ci/verify-response-signing-v1-vectors.py` step 6 check that the chain header
holds 1 to 6 entries (`chain-count`) before `validate_chain`. `validate_chain`
itself accepts an empty list when the pinned root issued the leaf.

1. Parse the leaf and the pinned root: size (`certificate-size`) and strict DER
   structure (`certificate-encoding`).
2. The certificate profile, for the leaf, then each intermediate on the path in
   path order (index 0 issued the leaf), then the pinned root. The path is built
   between the leaf and the root profile: an entry joins the path when it is the
   issuer of the last certificate, and is parsed and checked then. If no entry has
   the next AKI, the rule code is the read failure of the first entry that failed
   the read, else `key-identifier`. An entry is in the set when it passes the
   read and has an SKI and an AKI keyIdentifier of 16 to 64 bytes. A later entry
   with the same SKI replaces an earlier one. A path longer than 6 intermediates is
   `chain-count`. For each certificate:
   1. Extensions: each at most once, strict DER values and value types of the
      extensions that libdd-rc reads (`certificate-encoding`). Except for the root: no critical policy
      extension (`unsupported-constraint`), no unknown critical extension
      (`critical-extension`).
   2. The encoding and size of a present SKI and AKI (`key-identifier`).
   3. The nameConstraints of a CA (`name-constraints`), then the leaf SAN
      structure (`leaf-san`).
   4. The role rules. Leaf: basicConstraints and its pathLen, EKU
      (`leaf-basic-constraints`, `leaf-eku`). Intermediate: basicConstraints,
      path length, EKU
      (`intermediate-basic-constraints`, `intermediate-path-length`,
      `intermediate-eku`). The root has no role rule.
   5. The required SKI and AKI (`key-identifier`).
3. No entry in the set has the leaf SKI (`key-identifier`). A byte-identical copy
   of the leaf is not in the set. This check runs before the path is built.
4. Each link, from the leaf up to the pinned root: the issuer signature
   (`chain-link`, or `chain-root` for the root), then the names (`chain-name`, or
   `chain-root`).
5. For each CA with nameConstraints, from the path up to the pinned root, and
   for each certificate below it from the leaf up: the SAN entry tags
   (`name-constraints-permitted`), a malformed leaf dNSName under a dNSName
   subtree (`leaf-san`), then the subtree match (`name-constraints-permitted`).
   Then the site host (`leaf-site-host`).
6. The leaf lifetime (`leaf-lifetime`), then the time of the leaf and of each
   intermediate (`certificate-time`).
7. Each chain entry that is not on the path, in header order: the read
   (`certificate-encoding`, then `certificate-serial`), then the SKI and the AKI
   (`key-identifier`).
8. The serial of the leaf, each intermediate on the path and the pinned root
   (`certificate-serial`). `check_serials` is the reference.

### Expected host

The SDK takes the expected host from a table for each environment: the endpoint
gives the pinned roots and the host. The host is `ff-cdn.` + the configured site.
It is not the request host and not `@authority`.

| Site | Endpoint | Roots | Expected host |
| --- | --- | --- | --- |
| `datad0g.com` (staging) | `https://preview.ff-cdn.datad0g.com` | staging roots | `ff-cdn.datad0g.com` |
| Production sites | Confirm with RC | Confirm with RC | Confirm with RC |

A custom or proxy endpoint has no entry. In required mode, the SDK then rejects
every response (fail closed). The corpus cases give the site in the `site` field.

The staging edge leaves from tls-vault have no SAN today. The rotator must request
the SAN `ff-cdn.<site>`. The SDKs ship these rules in the same release round as
that rotator change.

The profile has no FFE EKU OID. Some fixture certificates carry the sample OID
`1.3.6.1.4.1.99999.1.1` next to codeSigning, as an example of another OID. No
rule accepts or requires it.

## Signer rules

The edge refuses to sign, and returns the response unsigned, when any of these is
true:

- `Content-Digest` is missing, malformed, or does not match the request body.
- `Accept-Signature` breaks a rule in the "Request" section.
- A request header that rule 3 needs has more than one field line, or a value that
  rule 5 rejects.

When the edge signs, it emits a low-s signature (`s <= n / 2`) and canonical Byte
Sequences.

### Skip reason

When a request shows v1 intent but the edge returns no proof, the edge adds this
response header:

```
x-datadog-feature-flags-signing-skipped: <reason>
```

| Reason | When |
| --- | --- |
| `request_digest_missing` | The request has no `Content-Digest`. |
| `request_digest_mismatch` | Any other `Content-Digest` failure: a malformed value, a parameter, a non-canonical Byte Sequence, more than one field line, or a digest that does not match the body. |
| `invalid_request` | `Accept-Signature` has the v1 `tag` but breaks a "Request" rule, or a request header that rule 3 needs breaks rule 5 or is absent. |
| `signing_unavailable` | The edge cannot sign: its credential or key fails a check. |

- A request that shows no v1 intent gets no skip header.
- The header is informative only. It is for logs and support.
- The SDK never trusts it. The SDK does not cover it, does not act on it, and
  does not change its decision because of it. A `required` SDK rejects an
  unsigned response with `missing-proof`, with or without this header.

A request that shows no v1 intent gets no skip header, whatever else it breaks.
Otherwise, when a request breaks more than one rule, any refusal code is valid.
Each corpus signer case breaks exactly one rule, except the case with no
`Accept-Signature` and no `Content-Digest`.

## Signature base

The base follows RFC 9421 section 2.5. Example for a POST with no query:

```
"@status": 200
"content-type": application/json
"x-datadog-feature-flags-content-digest": sha-256=:X48E9qOokqqrvdts8nOJRJN3OWDUoyWxBf7kbu9DBPE=:
"x-datadog-feature-flags-signing-certificate": MIIB...
"x-datadog-feature-flags-signing-chain": MIIB...,MIIB...
"@method";req: POST
"@authority";req: preview.ff-cdn.datad0g.com
"@path";req: /precompute-assignments
"@query";req: ?
"content-digest";req: sha-256=:...:
"dd-client-token";req: pub...
"@signature-params": ("@status" "content-type" ...);created=...;expires=...;nonce="...";keyid="...";alg="ecdsa-p256-sha256";tag="datadog.feature-flags.precomputed-assignments.v1"
```

- `@authority` is lowercase. An IPv6 host is in brackets. A port is present only
  when it is not the default for the scheme. This is the custom-transcript design rule.
- `@path` is the path of the request URL as the WHATWG URL parser gives it: dot
  segments are removed (`/a/./b/../c` becomes `/a/c`), and the path has the
  parser's percent-encoding. `@query` is `?` plus the query of the same parsed URL
  (`'q'"` becomes `%27q%27%22`), and `?` alone when the query is empty or absent
  (RFC 9421 section 2.2.7). The signer and the client compute both from the URL
  that the client sends, parsed the same way, not from raw request bytes. Every
  corpus URL is already in its parsed form. The `?` rule differs from the
  custom-transcript design, which signs `lp("")` when the URL has no `?`.
- Header values are trimmed of leading and trailing whitespace (RFC 9421 section 2.1).
- The `@signature-params` line is the parsed `feature-flags` member serialized again
  (RFC 8941 section 4.1). It is not a copy of the raw `Signature-Input` bytes. So
  extra whitespace that RFC 8941 allows does not change the base.
- The SDK must not log the signature base, because it contains the client token
  and `authorization` in clear text.

## CORS

A browser on another origin can send and read these headers only when the edge
lists them. The CORS responses of the edge include at least these names. The
edges also list other headers, for example the staging headers `x-rkyv-origin`
and `x-stream` (see "Unbound staging headers").

`Access-Control-Allow-Headers`:

- `Accept-Signature`
- `Content-Digest`
- `x-dd-feature-flags-signing` (unbound; see "Unbound staging headers")
- The request headers of the rule 2 allowed set that are not CORS-safelisted:
  `dd-client-token`, `authorization`, `content-type`, `dd-application-id`,
  `dd-assignment-token`, `dd-service`, `x-rkyv`, `x-dd-feature-flags-capabilities`.

`Access-Control-Expose-Headers`:

- `Signature`
- `Signature-Input`
- `x-datadog-feature-flags-content-digest`
- `x-datadog-feature-flags-signing-certificate`
- `x-datadog-feature-flags-signing-chain`
- `x-datadog-feature-flags-minimum-leaf-not-before`
- `x-datadog-feature-flags-signing-skipped`
- `DD-Flag-Selection-Ignored`

The edge drops the header names of the custom-transcript design from both lists:
`x-datadog-feature-flags-signature-version`, `x-datadog-feature-flags-request-nonce`,
`x-datadog-feature-flags-signature`, `x-datadog-feature-flags-issued-at`,
`x-datadog-feature-flags-expires-at`, `x-datadog-feature-flags-certificate-id`,
`x-datadog-feature-flags-signed-headers`, `x-datadog-feature-flags-signed-response-headers`
and `x-datadog-feature-flags-signing-intermediate`.

## Unbound staging headers

These request headers are staging-only. The signature does not cover them, and
they are not in the rule 2 allowed set. They do not change the response content.

- `test-drive-*` (every header with this prefix)
- `X-Use-Cache` (a cache bypass)
- `X-rkyv-origin`
- `X-stream`

This list is provisional. A decision on these headers is open. `x-rkyv` is a
different header: it is in the allowed set, and rule 3 binds it.

The SDKs also send the unbound request header `x-dd-feature-flags-signing`
with a signed request, for example
`x-dd-feature-flags-signing: profiles=("feature-flags-v1"), anchors=(:<base64 SHA-256 of the root DER SubjectPublicKeyInfo>:)`,
so that the edge can learn which roots a client trusts. It is an RFC 9651
dictionary with one anchor per pinned root, in pin order. It is not a covered
component: a client verifies against its own pins, so a changed value can only
cause a reject.

## Threat coverage

The rows refer to the black-box red-team report of 2026-11-21.

| Attack | Blocked by |
| --- | --- |
| Body tampering (1a to 1c) | `x-datadog-feature-flags-content-digest` and rule 12 |
| Replay to another nonce (2a) | rule 6 (`nonce`) |
| Replay to another subject, env or token (2b to 2d) | `content-digest;req`, `dd-client-token;req`, the edge request-digest check |
| Replay to another app or host (2e) | `@authority;req`, `dd-application-id;req` with rule 3 |
| Old response (2f) | rule 9 |
| Strip proof or downgrade (3a, 3b) | `required` mode rejects a response without label `feature-flags` |
| Attacker chain or leaf (4a to 4e) | rule 8, and the chain headers are covered |
| Proof header tricks (5a) | rules 5 and 7 |
| Unbound request headers (5e, D2) | rule 3 |
| Unsigned response header (5f) | rule 4 |
| Signature from another product or version | rule 6 (`tag`, `alg`) |

Not changed by v1: local device control (9), the leaf lifetime and revocation
(D1), and the edge signing data that it got from a stale cache (D4). The
temporary 120-day leaf cap makes the D1 window longer than the earlier 72 hours.

## Open questions

- Is a Datadog header for the response digest acceptable, or must signed responses use `Content-Encoding: identity` so the standard `Content-Digest` works?
- Must the edge bind the staging headers in "Unbound staging headers", or reject them in production?
- Do we keep a request capability in `x-dd-feature-flags-capabilities` for edge routing, or is `Accept-Signature` enough?
