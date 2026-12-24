"""Local release checks. Never print matched values or untrusted file names."""

import argparse
from collections import Counter
import hashlib
import io
import ipaddress
import json
import os
from pathlib import Path
import re
import struct
import sys
import zipfile
import zlib

from release_git import check_git


ROOT = Path(__file__).resolve().parents[1]
POLICY = Path(os.environ["LOCALAPPDATA"]) / "TiffLightViewer" / "release-privacy.json"
REQUIRED_TERMS = ("surname", "given", "full_name", "company", "personal_email", "legacy_account")
FILES = {
    "TiffLightViewer.exe", "TiffLightViewer.dll", "TiffLightViewer.deps.json",
    "TiffLightViewer.runtimeconfig.json", "decoder-files.json", "LICENSE", "README.md",
    "THIRD-PARTY-NOTICES.md", "Install-TiffDecoder.ps1", "DOTNET-APPHOST-LICENSE.txt",
    "DOTNET-APPHOST-THIRD-PARTY-NOTICES.txt",
}
SHA = re.compile(r"(?<![0-9a-f])[0-9a-f]{7,40}(?![0-9a-f])", re.I)
EMAIL = re.compile(r"[\w.+%-]+@(?:[a-z0-9-]+\.)+[a-z]{2,}", re.I)
PRIVATE_IP = re.compile(r"(?<![\d.])(?:10|172|192|169|100)(?:\.\d{1,3}){3}(?![\d.])")
UNC = re.compile(r"(?<![:/\\])(?:\\{2,4}|//)[\w.-]+(?:\\+|/)[\w.$-]+")
SHARED_ADDRESS_SPACE = ipaddress.IPv4Network((0x64400000, 10))
APPHOST_PDB = re.compile(
    rb"(?i)[a-z]:/a/_work/\d+/s/src/runtime/artifacts/obj/win-x64\.Release/corehost/apphost/standalone/apphost\.pdb"
)
CREDENTIAL = re.compile(
    r"-----BEGIN (?:[A-Z ]+ )?PRIVATE KEY(?: BLOCK)?-----"
    r"|\b(?:gh[pousr]_|github_pat_|glpat-|xox[baprs]-|sk-(?:proj-|live-|test-)?|npm_)[\w-]{20,}"
    r"|\b(?:AKIA|ASIA)[A-Z0-9]{16}\b|\bAIza[\w-]{35}\b"
    r"|\beyJ[\w-]{8,}\.eyJ[\w-]{8,}\.[\w-]{12,}"
    r"|(?:https?|ftp|ssh|postgresql|mysql)://[^/:\s]+:[^/\s]+@"
    r"""|(?<!\w)(?:\w+_)?(?:password|passwd|pwd|token|secret|api_?key|access_key|private_key)"""
    r"""["']?\s*[:=]\s*["'][^"'\r\n]+["']"""
    r"""|(?m:^[ \t]*(?:export\s+)?(?:\w+_)?(?:password|passwd|pwd|token|secret|api_?key|access_key|private_key)"""
    r"""\s*=\s*[^\s#]+)""", re.I,
)


def text_views(data):
    # ASCII paths and SHA tokens survive both UTF-8 and CP932. For binary
    # resources, examine UTF-16 strings at both possible byte alignments.
    if b"\0" not in data:
        for encoding in ("utf-8-sig", "cp932"):
            try:
                yield data.decode(encoding)
                return
            except UnicodeDecodeError:
                pass
    yield data.decode("latin1")
    if b"\0" in data:
        for encoding in ("utf-16-le", "utf-16-be"):
            for offset in (0, 1):
                yield data[offset:].decode(encoding, errors="replace")


class Scanner:
    def __init__(self):
        if POLICY.resolve().is_relative_to(ROOT):
            raise ValueError("Policy must be outside the repository")
        policy = json.loads(POLICY.read_text(encoding="utf-8-sig"))
        self.email = policy["email"]
        if not re.fullmatch(r"\d+\+fn-design-eng@users\.noreply\.github\.com", self.email):
            raise ValueError("Invalid approved identity")
        ids = policy["old_shas"]
        if not isinstance(ids, list) or not ids or not all(re.fullmatch(r"[a-fA-F0-9]{40}", s) for s in ids):
            raise ValueError("Invalid SHA inventory")
        self.old = {s[:n].lower() for s in ids for n in range(7, 41)}
        self.approved_notices = set(policy["approved_notice_sha256"])
        if not self.approved_notices or not all(re.fullmatch(r"[a-f0-9]{64}", s) for s in self.approved_notices):
            raise ValueError("Invalid SDK notice inventory")
        self.findings = Counter()
        self.patterns = {}
        terms = policy["terms"]
        for category in REQUIRED_TERMS:
            values = terms[category]
            if not isinstance(values, list) or not values or not all(isinstance(v, str) and v.strip() for v in values):
                raise ValueError("Missing privacy terms")
        for key in ("USERNAME", "USERPROFILE", "COMPUTERNAME"):
            terms[key] = [os.environ[key]]
        for category in (*REQUIRED_TERMS, "USERNAME", "USERPROFILE", "COMPUTERNAME"):
            patterns = set()
            for value in terms[category]:
                if not value.strip():
                    raise ValueError("Empty privacy term")
                for encoding in ("utf-8", "cp932", "utf-16-le", "utf-16-be"):
                    try:
                        raw = value.encode(encoding)
                    except UnicodeEncodeError:
                        continue
                    separator = b"(?:" + b"|".join(re.escape(s.encode(encoding)) for s in ("\\", "/")) + b")+"
                    patterns.add(separator.join(re.escape(part) for part in raw.split("\\".encode(encoding))))
            self.patterns[category] = re.compile(b"|".join(sorted(patterns)), re.I)

    def issue(self, label, category):
        self.findings[label, category] += 1

    def check(self, label, data):
        for category, pattern in self.patterns.items():
            if pattern.search(data):
                self.issue(label, category)
        if label.startswith("git-image-"):
            # Compressed pixels can resemble addresses and paths. Inspect the
            # metadata separately, including compressed PNG text chunks.
            if data.startswith(b"\x89PNG\r\n\x1a\n"):
                offset = 8
                while offset < len(data):
                    length, kind = struct.unpack_from(">I4s", data, offset)
                    chunk = data[offset + 8:offset + 8 + length]
                    offset += length + 12
                    if offset > len(data):
                        raise ValueError("Invalid PNG")
                    if kind in (b"tEXt", b"iTXt", b"zTXt", b"eXIf"):
                        self.check("image metadata", chunk)
                        if kind == b"zTXt":
                            self.check("image metadata", zlib.decompress(chunk.split(b"\0", 1)[1][1:]))
                        if kind == b"iTXt":
                            parts = chunk.split(b"\0", 1)[1]
                            if parts[0] == 1:
                                self.check("image metadata", zlib.decompress(parts[2:].split(b"\0", 2)[2]))
            if any(m[0].decode().lower() in self.old for m in re.finditer(
                rb"(?i)(?<![0-9a-f])[0-9a-f]{7,40}(?![0-9a-f])", data
            )):
                self.issue(label, "old_sha")
            return
        sdk_notice = label == "DOTNET-APPHOST-THIRD-PARTY-NOTICES.txt"
        if sdk_notice and hashlib.sha256(data).hexdigest() not in self.approved_notices:
            self.issue(label, "sdk_notice_review")
        for text in text_views(data):
            if any(match[0].lower() in self.old for match in SHA.finditer(text)):
                self.issue(label, "old_sha")
            if CREDENTIAL.search(text):
                self.issue(label, "credential")
            if re.search(r"(?i)\b[A-Z]:[\\/]+(?:users|documents and settings)[\\/]+", text):
                self.issue(label, "user_path")
            if UNC.search(text):
                self.issue(label, "network_share")
            for match in PRIVATE_IP.finditer(text):
                try:
                    address = ipaddress.IPv4Address(match[0])
                except ValueError:
                    continue
                if not (address.is_private or address in SHARED_ADDRESS_SPACE):
                    continue
                prefix = text[max(0, match.start() - 40):match.start()]
                if label == "TiffLightViewer.dll" and (
                    prefix.endswith(", Version=") or prefix.endswith("PresentationBuildTasks\x08")
                ):
                    continue
                self.issue(label, "private_ip")
            if not sdk_notice:
                for address in EMAIL.findall(text):
                    if address.casefold() != self.email:
                        self.issue(label, "unapproved_email")


def check_pe(scanner, name, data):
    # PE debug records contain CodeView paths or deflated portable PDB data.
    def number(offset):
        return struct.unpack_from("<I", data, offset)[0]

    header = number(0x3C)
    if data[:2] != b"MZ" or data[header:header + 4] != b"PE\0\0":
        raise ValueError("Bad PE header")
    sections = struct.unpack_from("<H", data, header + 6)[0]
    size, magic = struct.unpack_from("<HxxH", data, header + 20)
    optional = header + 24
    directories = optional + {0x10B: 96, 0x20B: 112}[magic]
    if directories + 56 > optional + size:
        raise ValueError("Missing PE directories")
    if number(directories + 36):
        scanner.issue(name, "signature_review")
    debug_rva, length = struct.unpack_from("<II", data, directories + 48)
    if not length:
        return
    if length % 28:
        raise ValueError("Invalid debug directory")
    for index in range(sections):
        section = optional + size + 40 * index
        rva, raw_size, raw_start = struct.unpack_from("<III", data, section + 12)
        if rva <= debug_rva and debug_rva + length <= rva + raw_size:
            start = raw_start + debug_rva - rva
            break
    else:
        raise ValueError("Debug directory not mapped")
    for pos in range(start, start + length, 28):
        kind, count, _, offset = struct.unpack_from("<IIII", data, pos + 12)
        block = data[offset:offset + count]
        if len(block) != count:
            raise ValueError("Truncated debug record")
        if kind == 2:
            if not block.startswith(b"RSDS"):
                raise ValueError("Unknown CodeView record")
            path = block[24:].rstrip(b"\0")
            scanner.check(name + " PDB", path)
            if re.search(rb"(?i)[a-z]:[\\/]|^\\\\", path) and not (
                name == "TiffLightViewer.exe" and APPHOST_PDB.fullmatch(path.replace(b"\\", b"/"))
            ):
                scanner.issue(name, "absolute_pdb_path")
        elif kind == 17:
            if not block.startswith(b"MPDB"):
                raise ValueError("Invalid embedded PDB")
            pdb = zlib.decompress(block[8:], -15)
            if len(pdb) != struct.unpack_from("<I", block, 4)[0]:
                raise ValueError("Invalid embedded PDB size")
            scanner.check(name + " embedded PDB", pdb)


def check_zip(scanner, path):
    content = path.read_bytes()
    scanner.check("ZIP name", path.name.encode())
    with zipfile.ZipFile(io.BytesIO(content)) as archive:
        scanner.check("ZIP comment", archive.comment)
        seen = set()
        for entry in archive.infolist():
            scanner.check("ZIP entry", entry.filename.encode() + b"\0" + entry.comment + b"\0" + entry.extra)
            if entry.filename == "TiffLightViewer/" and entry.is_dir():
                continue
            name = entry.filename.removeprefix("TiffLightViewer/")
            if entry.filename != "TiffLightViewer/" + name or name not in FILES or name in seen:
                raise ValueError("Unexpected archive layout")
            seen.add(name)
            data = archive.read(entry)
            scanner.check(name, data)
            if name.endswith((".exe", ".dll")):
                check_pe(scanner, name, data)
        if seen != FILES:
            raise ValueError("Incomplete archive")
    return hashlib.sha256(content).hexdigest()


def main():
    parser = argparse.ArgumentParser(description="Check TiffLightViewer before publishing")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--identity-only", action="store_true")
    mode.add_argument("--zip-only", action="store_true")
    parser.add_argument("--zip", type=Path)
    parser.add_argument("--notes", type=Path)
    parser.add_argument("--ref", action="append", default=[])
    args = parser.parse_args()
    if args.identity_only and (args.zip or args.notes or args.ref):
        parser.error("--identity-only does not accept release inputs")
    if args.zip_only and (not args.zip or args.notes or args.ref):
        parser.error("--zip-only requires only --zip")
    if not args.identity_only and not args.zip_only and bool(args.zip) != bool(args.notes):
        parser.error("For a release, provide both --zip and --notes")
    stage = "policy"
    try:
        scanner = Scanner()
        stage = "Git"
        check_git(ROOT, scanner, args.ref, args.identity_only or args.zip_only)
        if args.notes:
            stage = "release notes"
            notes = args.notes.read_bytes()
            if not notes.strip():
                raise ValueError("Empty release notes")
            scanner.check("release notes", notes)
        if args.zip:
            stage = "ZIP"
            digest = check_zip(scanner, args.zip)
    except Exception as error:
        print(f"FAIL: {stage} ({type(error).__name__})", file=sys.stderr)
        return 2
    if scanner.findings:
        for (label, category), count in scanner.findings.items():
            print(f"FAIL: {label} / {category} / {count}", file=sys.stderr)
        return 1
    if args.zip:
        print(f"ZIP SHA-256: {digest}")
    print("PASS: " + ("identity" if args.identity_only else "identity and ZIP" if args.zip_only
                       else "Git, release notes and ZIP" if args.zip else "Git"))
    return 0


if __name__ == "__main__":
    sys.exit(main())
