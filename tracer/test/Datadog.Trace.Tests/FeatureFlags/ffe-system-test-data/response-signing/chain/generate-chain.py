#!/usr/bin/env python3
"""Generates the chain/ credentials and roots in the RC certificate profile.

Each chain has the RC shape: root R1, S1 (pathLen 1), A1 (pathLen 0, critical
nameConstraints permitted DNS:ff-cdn.datad0g.com) and a leaf with no
basicConstraints, EKU codeSigning and SAN DNS:ff-cdn.datad0g.com. The keys are
synthetic keys of v1_certificates.py, derived from public labels. They are test
data only. Never trust these keys or certificates outside tests.

It also writes manifest.json. The files do not change between runs, so a second
run must leave `git diff` empty. Then run `python3 response-signing/generate-v1.py` to update the corpus and the
manifest hashes.

    python3 response-signing/chain/generate-chain.py
"""
import base64
import hashlib
import json
from pathlib import Path
import sys

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
import v1_certificates as pki  # noqa: E402

# Leaf windows of 72 hours and 30 seconds around the manifest `now`, as in the earlier credentials. The leaves start
# one second apart, so an older and a newer leaf test the leaf floor (`minimum-leaf-not-before`):
# rotated-lower-intermediate has a later leaf than two-intermediates.
LEAF_WINDOW = ("2026-11-18T00:00:00", "2026-11-21T00:00:00")
EARLY = ("2026-11-18T04:20:22", "2026-11-21T04:20:52")
MIDDLE = ("2026-11-18T04:20:23", "2026-11-21T04:20:53")
LATE = ("2026-11-18T04:20:24", "2026-11-21T04:20:54")
A1_WINDOW = ("2026-09-13T00:00:00", "2027-09-13T00:00:00")
S1_WINDOW = ("2026-09-12T00:00:00", "2031-09-11T00:00:00")
HOST = pki.dns_name(pki.RC_HOST)
A1_NAME = pki.RC_HOST + " Synthetic Attestation A1"
SERVER_AUTH_EKU = "1.3.6.1.5.5.7.3.1"


def s1_under(label, root):
    return pki.make_rc_ca(label, "Synthetic Attestation S1", root, *S1_WINDOW, 1)


def a1_under(label, issuer):
    return pki.make_rc_ca(label, A1_NAME, issuer, *A1_WINDOW, 0,
                          constraints=pki.name_constraints_value([HOST]))


def leaf_under(label, issuer, window=LEAF_WINDOW, **options):
    return pki.make_rc_leaf(label, issuer, *window, **options)


def pem(node):
    body = base64.b64encode(node.der).decode()
    lines = [body[index:index + 64] for index in range(0, len(body), 64)]
    return "-----BEGIN CERTIFICATE-----\n" + "\n".join(lines) + "\n-----END CERTIFICATE-----\n"


def credential(name, leaf, intermediates):
    return name, {"version": 1, "generation": name[:-len(".json")],
                  "private_key_pkcs8_der_base64": base64.b64encode(leaf.key.pkcs8()).decode(),
                  "certificate_der_base64": base64.b64encode(leaf.der).decode(),
                  "intermediates_der_base64": [base64.b64encode(item.der).decode() for item in intermediates]}


def build():
    """Returns ({file name: text}, ) for each generated file."""
    root_a = pki.make_rc_root("chain-root-a", common_name="Synthetic Attestation Root A")
    root_b = pki.make_rc_root("chain-root-b", common_name="Synthetic Attestation Root B")
    unpinned = pki.make_rc_root("chain-root-unpinned", common_name="Synthetic Attestation Root Unpinned")
    s1_a = s1_under("chain-s1-a", root_a)
    a1_a = a1_under("chain-a1-a", s1_a)
    a1_rotated = a1_under("chain-a1-a-rotated", s1_a)
    a1_direct = a1_under("chain-a1-direct", root_a)
    s1_b = s1_under("chain-s1-b", root_b)
    a1_b = a1_under("chain-a1-b", s1_b)
    s1_unpinned = s1_under("chain-s1-unpinned", unpinned)
    a1_unpinned = a1_under("chain-a1-unpinned", s1_unpinned)

    credentials = dict([
        credential("two-intermediates.json", leaf_under("chain-leaf-two", a1_a, EARLY), [a1_a, s1_a]),
        credential("backup-root.json", leaf_under("chain-leaf-backup", a1_b, EARLY), [a1_b, s1_b]),
        credential("rotated-lower-intermediate.json", leaf_under("chain-leaf-rotated", a1_rotated, MIDDLE),
                   [a1_rotated, s1_a]),
        credential("one-intermediate.json", leaf_under("chain-leaf-one", a1_direct, MIDDLE), [a1_direct]),
        credential("other-product.json", leaf_under("chain-leaf-other-product", a1_direct, MIDDLE,
                                                    purposes=(pki.OTHER_PRODUCT_EKU,)), [a1_direct]),
        credential("codesigning-leaf.json", leaf_under("chain-leaf-codesigning", a1_direct, LATE), [a1_direct]),
        credential("server-auth-leaf.json", leaf_under("chain-leaf-server-auth", a1_direct, LATE,
                                                       purposes=(SERVER_AUTH_EKU,)),
                   [a1_direct]),
        credential("request-host-leaf.json", leaf_under("chain-leaf-request-host", a1_direct, LATE,
                                                        names=("preview." + pki.RC_HOST,)), [a1_direct]),
        credential("missing-upper-intermediate.json", leaf_under("chain-leaf-missing-upper", a1_a, MIDDLE), [a1_a]),
        credential("unrelated-root.json", leaf_under("chain-leaf-unrelated", a1_unpinned, LATE),
                   [a1_unpinned, s1_unpinned]),
    ])

    # Root variants: one root key and subject, so each variant anchors root-eku-chain.json.
    root_key = pki.Key("chain-root-eku")
    variant = lambda label, **options: pki.make_rc_root(label, key=root_key, path_length=options.pop("path_length", 1),
                                                       common_name="Synthetic Attestation Root EKU", **options)
    roots = {
        "root-eku-none.pem": variant("chain-root-eku-none"),
        "root-eku-ffe.pem": variant("chain-root-eku-ffe", purposes=(pki.FFE_EKU,)),
        "root-eku-any.pem": variant("chain-root-eku-any", purposes=(pki.ANY_EKU,)),
        "root-eku-codesigning-ffe.pem": variant("chain-root-eku-codesigning-ffe",
                                                purposes=(pki.CODE_SIGNING_EKU, pki.FFE_EKU)),
        "root-eku-codesigning.pem": variant("chain-root-eku-codesigning", purposes=(pki.CODE_SIGNING_EKU,)),
        "root-eku-server-auth.pem": variant("chain-root-eku-server-auth", purposes=(SERVER_AUTH_EKU,)),
        "root-pathlen-0.pem": variant("chain-root-pathlen-0", path_length=0),
    }
    a1_eku = a1_under("chain-a1-eku", roots["root-eku-none.pem"])
    credentials.update([credential("root-eku-chain.json", leaf_under("chain-leaf-eku", a1_eku), [a1_eku])])

    files = {name: json.dumps(value, indent=2) + "\n" for name, value in credentials.items()}
    files.update({name: pem(node) for name, node in roots.items()})
    files["root-a.pem"], files["root-b.pem"] = pem(root_a), pem(root_b)
    return files


NOW = 1795089600  # 2026-11-19T12:00:00Z
SITE = pki.RC_SITE
ACCEPT = {"expected": "accept"}
ENTRIES = {
    "backup-root.json": {"anchor": "root-b.pem", **ACCEPT},
    "codesigning-leaf.json": {"anchor": "root-a.pem", **ACCEPT,
                              "note": "codeSigning is the RC leaf EKU, so a leaf with only codeSigning is accepted"},
    "generate-chain.py": {"role": "generator for the credentials, the roots and this manifest"},
    "missing-upper-intermediate.json": {"anchor": "root-a.pem", "expected": "reject: no pinned root issued the chain",
                                        "rejection_reason": "key-identifier"},
    "one-intermediate.json": {"anchor": "root-a.pem", **ACCEPT},
    "other-product.json": {"anchor": "root-a.pem", "expected": "reject: leaf EKU", "rejection_reason": "leaf-eku"},
    "request-host-leaf.json": {"anchor": "root-a.pem", "expected": "reject: the leaf SAN is the request host",
                               "rejection_reason": "leaf-site-host"},
    "root-a.pem": {"role": "pinned test root A"},
    "root-b.pem": {"role": "pinned test root B"},
    "root-eku-any.pem": {"credential": "root-eku-chain.json", **ACCEPT},
    "root-eku-chain.json": {"role": "credential that each root-eku-* and root-pathlen-0 variant can anchor"},
    "root-eku-codesigning-ffe.pem": {"credential": "root-eku-chain.json", **ACCEPT},
    "root-eku-codesigning.pem": {"credential": "root-eku-chain.json", **ACCEPT,
                                 "note": "an issuer EKU with codeSigning is accepted"},
    "root-eku-ffe.pem": {"credential": "root-eku-chain.json", **ACCEPT,
                         "note": "libdd-rc does not check the EKU of the pinned root"},
    "root-eku-none.pem": {"credential": "root-eku-chain.json", **ACCEPT},
    "root-eku-server-auth.pem": {"credential": "root-eku-chain.json", **ACCEPT,
                                 "note": "libdd-rc does not check the EKU of the pinned root"},
    "root-pathlen-0.pem": {"credential": "root-eku-chain.json", **ACCEPT,
                           "note": "libdd-rc does not check the path length of the pinned root"},
    "rotated-lower-intermediate.json": {"anchor": "root-a.pem", **ACCEPT},
    "server-auth-leaf.json": {"anchor": "root-a.pem", "expected": "reject: leaf EKU", "rejection_reason": "leaf-eku"},
    "staging-us1-dc-intermediate.pem": {"role": "real us1.staging DC intermediate; must chain to the pinned staging root"},
    "two-intermediates.json": {"anchor": "root-a.pem", **ACCEPT},
    "unrelated-root.json": {"anchor": "root-a.pem", "expected": "reject: no pinned root issued the chain",
                            "rejection_reason": "key-identifier"},
}


def main():
    for name, text in sorted(build().items()):
        (HERE / name).write_text(text)
        print(f"chain/{name}")
    files = {name: {"sha256": hashlib.sha256((HERE / name).read_bytes()).hexdigest(), **entry}
             for name, entry in sorted(ENTRIES.items())}
    manifest = {"schema_version": 1, "now": NOW, "site": SITE, "files": files}
    (HERE / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n")
    print("chain/manifest.json")


if __name__ == "__main__":
    main()
