#!/usr/bin/env python3
"""
Uploads release artifacts to VirusTotal, waits for the analysis, and writes a JUnit report.

Our API key has a small quota (500 requests/day, 4 requests/minute), so we upload each package
as a whole (VT unpacks archives itself) rather than every file inside it, and we keep a tight
budget on the number of requests per run. Every request to VirusTotal - including the upload
and every poll - counts against the quota.

Usage:
    VT_API_KEY=... python3 virustotal-scan.py --output vt-junit.xml <file> [<file> ...]

    # Scan the binaries inside a flagged archive one by one (expensive, use by hand):
    VT_API_KEY=... python3 virustotal-scan.py --expand --max-calls 200 <archive>

Exits non-zero if any file has detections, or if any file could not be scanned. A file that was
not scanned is never reported as clean.

Modelled on the datadog-agent's tasks/virustotal.py.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import shutil
import sys
import tempfile
import time
import urllib.error
import urllib.request
import uuid
import xml.etree.ElementTree as ET
import zipfile
from dataclasses import dataclass, field
from pathlib import Path, PurePosixPath

API_BASE = "https://www.virustotal.com/api/v3"
GUI_BASE = "https://www.virustotal.com/gui/file"

# POST /files accepts up to 32MB; anything bigger must go via /files/upload_url (max 650MB)
DIRECT_UPLOAD_LIMIT = 32 * 1024 * 1024
MAX_UPLOAD_SIZE = 650 * 1024 * 1024

# File types scanned individually in --expand mode
EXPAND_EXTENSIONS = {".dll", ".exe", ".so", ".dylib", ".msi", ".ps1", ".sh", ".cmd"}


class ScanError(Exception):
    pass


class BudgetExceeded(ScanError):
    pass


class VirusTotalClient:
    """Minimal VT v3 client that counts and paces every request."""

    def __init__(self, api_key: str, min_interval: float, max_calls: int, max_retries: int = 3):
        self._api_key = api_key
        self._min_interval = min_interval
        self._max_calls = max_calls
        self._max_retries = max_retries
        self._last_call = 0.0
        self.calls = 0

    def _request(self, method: str, url: str, body=None, headers: dict | None = None, allow_404=False):
        for attempt in range(self._max_retries + 1):
            if self.calls >= self._max_calls:
                raise BudgetExceeded(
                    f"Reached the request budget of {self._max_calls} calls; aborting so we don't exhaust "
                    f"the daily VirusTotal quota. Re-run with a larger --max-calls if this is expected."
                )

            wait = self._last_call + self._min_interval - time.monotonic()
            if wait > 0:
                time.sleep(wait)

            req = urllib.request.Request(url, data=body() if callable(body) else body, method=method)
            req.add_header("x-apikey", self._api_key)
            req.add_header("accept", "application/json")
            for k, v in (headers or {}).items():
                req.add_header(k, v)

            self.calls += 1
            self._last_call = time.monotonic()
            try:
                with urllib.request.urlopen(req, timeout=600) as resp:
                    return json.loads(resp.read() or b"{}")
            except urllib.error.HTTPError as e:
                if e.code == 404 and allow_404:
                    return None
                detail = e.read().decode("utf-8", "replace")[:500]
                # 429 = QuotaExceededError (per-minute) or TooManyRequests; 5xx = transient
                if (e.code == 429 or e.code >= 500) and attempt < self._max_retries:
                    backoff = 60 * (attempt + 1)
                    print(f"  VirusTotal returned {e.code}, retrying in {backoff}s: {detail}")
                    time.sleep(backoff)
                    continue
                raise ScanError(f"{method} {url} failed with HTTP {e.code}: {detail}") from e
            except urllib.error.URLError as e:
                if attempt < self._max_retries:
                    print(f"  Network error calling VirusTotal, retrying: {e}")
                    time.sleep(30)
                    continue
                raise ScanError(f"{method} {url} failed: {e}") from e

        raise ScanError(f"{method} {url} failed after {self._max_retries} retries")

    def get_file_report(self, sha256: str) -> dict | None:
        result = self._request("GET", f"{API_BASE}/files/{sha256}", allow_404=True)
        return result.get("data") if result else None

    def upload(self, path: Path) -> str:
        size = path.stat().st_size
        if size > MAX_UPLOAD_SIZE:
            raise ScanError(f"{path.name} is {size} bytes, larger than VirusTotal's {MAX_UPLOAD_SIZE} byte limit")

        if size > DIRECT_UPLOAD_LIMIT:
            url = self._request("GET", f"{API_BASE}/files/upload_url")["data"]
        else:
            url = f"{API_BASE}/files"

        boundary = uuid.uuid4().hex
        head = (
            f"--{boundary}\r\n"
            f'Content-Disposition: form-data; name="file"; filename="{path.name}"\r\n'
            f"Content-Type: application/octet-stream\r\n\r\n"
        ).encode()
        tail = f"\r\n--{boundary}--\r\n".encode()

        def body():
            # Stream the file rather than loading a ~200MB package into memory.
            # A fresh generator per attempt, so retries re-send the whole file.
            def gen():
                yield head
                with open(path, "rb") as f:
                    while chunk := f.read(1024 * 1024):
                        yield chunk
                yield tail

            return gen()

        headers = {
            "Content-Type": f"multipart/form-data; boundary={boundary}",
            "Content-Length": str(len(head) + size + len(tail)),
        }
        return self._request("POST", url, body=body, headers=headers)["data"]["id"]

    def get_analysis(self, analysis_id: str) -> dict:
        return self._request("GET", f"{API_BASE}/analyses/{analysis_id}")["data"]


@dataclass
class ScanResult:
    name: str
    sha256: str
    report: dict | None = None
    error: str | None = None
    reused: bool = False
    malicious: list[str] = field(default_factory=list)
    suspicious: list[str] = field(default_factory=list)
    ignored: list[str] = field(default_factory=list)

    @property
    def failed(self) -> bool:
        return self.error is not None or bool(self.malicious) or bool(self.suspicious)

    @property
    def url(self) -> str:
        return f"{GUI_BASE}/{self.sha256}"


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        while chunk := f.read(1024 * 1024):
            h.update(chunk)
    return h.hexdigest()


def is_recent(report: dict, max_age_days: float) -> bool:
    last = report.get("attributes", {}).get("last_analysis_date")
    return bool(last) and (time.time() - last) < max_age_days * 86400


def classify(result: ScanResult, ignore: set[tuple[str, str]]):
    """Split the engine verdicts into malicious/suspicious/ignored (format matches the agent's)."""
    findings = result.report.get("attributes", {}).get("last_analysis_results", {}) or {}
    for engine, v in sorted(findings.items()):
        category = v.get("category")
        if category not in ("malicious", "suspicious"):
            continue
        engine_name = v.get("engine_name") or engine
        line = (
            f"{engine_name} ({v.get('engine_version') or 'N/A'} - {v.get('engine_update') or ''}) "
            f"-> {category}: {v.get('result', '')}"
        )
        if (engine_name.lower(), result.sha256) in ignore:
            result.ignored.append(line)
        elif category == "malicious":
            result.malicious.append(line)
        else:
            result.suspicious.append(line)


def scan_file(client: VirusTotalClient, path: Path, display_name: str, args, ignore) -> ScanResult:
    sha = sha256_file(path)
    result = ScanResult(name=display_name, sha256=sha)
    print(f"Scanning {display_name} ({path.stat().st_size:,} bytes)")
    print(f"  SHA256: {sha}")
    print(f"  {result.url}")

    try:
        report = client.get_file_report(sha)
        if report and is_recent(report, args.max_age_days):
            print("  VirusTotal already has a recent analysis for this file, reusing it")
            result.report = report
            result.reused = True
        else:
            analysis_id = client.upload(path)
            print(f"  Uploaded, analysis id: {analysis_id}")

            status = "queued"
            for _ in range(args.max_polls):
                time.sleep(args.poll_interval)
                status = client.get_analysis(analysis_id).get("attributes", {}).get("status", "unknown")
                print(f"  Analysis status: {status}")
                if status == "completed":
                    break
            if status != "completed":
                raise ScanError(
                    f"Analysis did not complete after {args.max_polls} polls "
                    f"({args.max_polls * args.poll_interval}s), last status '{status}'"
                )

            result.report = client.get_file_report(sha)
            if result.report is None:
                raise ScanError("Analysis completed but VirusTotal has no file report")

        classify(result, ignore)
    except BudgetExceeded:
        raise
    except ScanError as e:
        result.error = str(e)

    stats = (result.report or {}).get("attributes", {}).get("last_analysis_stats", {})
    if result.error:
        print(f"  ERROR: {result.error}")
    else:
        print(
            f"  Result: malicious={len(result.malicious)} suspicious={len(result.suspicious)} "
            f"ignored={len(result.ignored)} (undetected={stats.get('undetected', '?')}, "
            f"unsupported={stats.get('type-unsupported', '?')}, timeout={stats.get('timeout', '?')})"
        )
        for line in result.malicious + result.suspicious:
            print(f"    {line}")
    return result


def expand_archive(archive: Path, target: Path) -> list[tuple[Path, str]]:
    """Extract the scannable binaries from a zip/nupkg, de-duplicated by content."""
    files = []
    seen = set()
    with zipfile.ZipFile(archive) as zf:
        for info in zf.infolist():
            name = PurePosixPath(info.filename)
            if info.is_dir() or name.suffix.lower() not in EXPAND_EXTENSIONS:
                continue
            # Guard against zip-slip: never write outside the target directory
            if name.is_absolute() or ".." in name.parts:
                raise ScanError(f"Refusing to extract suspicious path {info.filename} from {archive.name}")
            dest = target / Path(*name.parts)
            dest.parent.mkdir(parents=True, exist_ok=True)
            with zf.open(info) as src, open(dest, "wb") as dst:
                shutil.copyfileobj(src, dst)
            sha = sha256_file(dest)
            if sha in seen:
                continue
            seen.add(sha)
            files.append((dest, f"{archive.name}/{info.filename}"))
    return files


def write_junit(results: list[ScanResult], output: Path, calls: int):
    suites = ET.Element("testsuites")
    suite = ET.SubElement(
        suites,
        "testsuite",
        attrib={
            "name": "VirusTotal Scan",
            "tests": str(len(results)),
            "failures": str(sum(1 for r in results if r.failed and not r.error)),
            "errors": str(sum(1 for r in results if r.error)),
            "time": "0",
            "timestamp": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        },
    )
    props = ET.SubElement(suite, "properties")
    ET.SubElement(props, "property", attrib={"name": "vt.api_call_count", "value": str(calls)})

    for r in results:
        case = ET.SubElement(suite, "testcase", attrib={"classname": "virustotal", "name": r.name, "time": "0"})
        attributes = (r.report or {}).get("attributes", {})
        out = [
            f"File: {r.name}",
            f"SHA256: {r.sha256}",
            f"Report: {r.url}",
            f"Reused existing analysis: {r.reused}",
            f"Signature verified: {attributes.get('signature_info', {}).get('verified', 'N/A')}",
            f"Analysis stats: {json.dumps(attributes.get('last_analysis_stats', {}))}",
        ]
        if r.ignored:
            out += ["", "Ignored detections:"] + r.ignored

        # Best effort: VT lists the archive contents it inspected for zip-like files
        contained = attributes.get("bundle_info", {}).get("contained", [])
        if contained:
            out += ["", "Contents analysed by VirusTotal (best effort):"]
            out += [f"  {c.get('name', c.get('sha256', '?'))}" for c in contained if isinstance(c, dict)]

        if r.error:
            ET.SubElement(case, "error", attrib={"message": "VirusTotal scan did not complete"}).text = r.error
        elif r.malicious or r.suspicious:
            failure = ET.SubElement(case, "failure", attrib={"message": "VirusTotal detections found"})
            failure.text = "\n".join(
                [f"Detections: malicious={len(r.malicious)} suspicious={len(r.suspicious)}", "", "Malicious engines:"]
                + r.malicious
                + ["", "Suspicious engines:"]
                + r.suspicious
            )
        ET.SubElement(case, "system-out").text = "\n".join(out)

    output.parent.mkdir(parents=True, exist_ok=True)
    ET.ElementTree(suites).write(output, encoding="UTF-8", xml_declaration=True)


def load_ignore_list(path: Path | None) -> set[tuple[str, str]]:
    """
    A JSON list of triaged false positives:
    [{"engine": "SomeEngine", "sha256": "...", "reason": "why this is a false positive"}]
    """
    if not path:
        return set()
    entries = json.loads(path.read_text())
    ignore = set()
    for e in entries:
        if not e.get("reason"):
            raise ScanError(f"Ignore-list entry {e} must have a 'reason'")
        ignore.add((e["engine"].lower(), e["sha256"].lower()))
    return ignore


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("files", nargs="+", type=Path, help="Files to scan")
    parser.add_argument("--output", type=Path, default=Path("vt-junit.xml"), help="JUnit XML output path")
    parser.add_argument("--max-calls", type=int, default=60, help="Abort once this many API requests are made")
    parser.add_argument("--min-interval", type=float, default=15, help="Minimum seconds between API requests")
    parser.add_argument("--poll-interval", type=float, default=60, help="Seconds between analysis polls")
    parser.add_argument("--max-polls", type=int, default=8, help="Maximum analysis polls per file")
    parser.add_argument("--max-age-days", type=float, default=30, help="Reuse existing VT analyses newer than this")
    parser.add_argument("--ignore-file", type=Path, help="JSON list of triaged (engine, sha256) false positives")
    parser.add_argument("--expand", action="store_true", help="Scan the binaries inside each archive individually")
    args = parser.parse_args()

    api_key = os.environ.get("VT_API_KEY", "").strip()
    if not api_key:
        print("VT_API_KEY is not set", file=sys.stderr)
        return 2

    missing = [str(f) for f in args.files if not f.is_file()]
    if missing:
        print(f"Files not found: {', '.join(missing)}", file=sys.stderr)
        return 2

    ignore = load_ignore_list(args.ignore_file)
    client = VirusTotalClient(api_key, args.min_interval, args.max_calls)
    results: list[ScanResult] = []
    exit_code = 0

    with tempfile.TemporaryDirectory(prefix="vt-scan-") as tmp:
        targets = []
        for f in args.files:
            if args.expand:
                targets += expand_archive(f, Path(tmp) / f.name)
            else:
                targets.append((f, f.name))

        print(f"Scanning {len(targets)} file(s) with a budget of {args.max_calls} API requests\n")
        try:
            for path, name in targets:
                results.append(scan_file(client, path, name, args, ignore))
                print(f"  API requests used so far: {client.calls}\n")
        except BudgetExceeded as e:
            print(f"ERROR: {e}", file=sys.stderr)
            scanned = {r.name for r in results}
            for path, name in targets:
                if name not in scanned:
                    results.append(ScanResult(name=name, sha256=sha256_file(path), error=str(e)))
            exit_code = 1

    write_junit(results, args.output, client.calls)
    print(f"JUnit report written to {args.output}")
    print(f"Total VirusTotal API requests: {client.calls}\n")

    print("Summary:")
    for r in results:
        if r.error:
            status = "ERROR"
        elif r.failed:
            status = f"DETECTED (malicious={len(r.malicious)}, suspicious={len(r.suspicious)})"
        else:
            status = "clean"
        print(f"  {status:<45} {r.name}  {r.url}")

    if any(r.failed for r in results):
        print("\nVirusTotal scan failed: detections were found or some files could not be scanned", file=sys.stderr)
        exit_code = 1
    return exit_code


if __name__ == "__main__":
    sys.exit(main())
