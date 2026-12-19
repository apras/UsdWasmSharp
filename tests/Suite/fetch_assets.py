#!/usr/bin/env python3
"""Fetch pinned open-source USD test assets into a cache outside the repo.

Assets are declared in assets.json (next to this script).  Nothing is ever
written into the test tree: downloads and extracted files live in the cache
directory (default ~/.cache/usdwasmsharp-test-assets, override with
--cache-dir or the USDWASM_TEST_ASSET_CACHE environment variable).

Two entry kinds are supported:

  archive  One pinned archive (e.g. a GitHub codeload tarball at a pinned
           commit).  Verified against the recorded sha256, extracted with a
           path-traversal guard.  "stripComponents" drops leading path
           components (codeload tarballs wrap everything in <repo>-<sha>/).
  files    An explicit file list fetched from a pinned raw-file base URL
           (used for single assets inside a large repository, where the
           whole-repo tarball would be hundreds of MB).  Each file is
           verified against its own recorded sha256.

Entries marked "restricted": true are NOT open source (e.g. Pixar sample
assets under the USD Asset EULA: personal, non-commercial testing only, no
distribution).  They are skipped unless --include-restricted is passed.
The default asset set contains no restricted entries; see notes in
assets.json.

On success a resolved manifest is written to <cache>/resolved.json:
  [{"id": ..., "rootPath": <absolute path>, "license": ..., "source": ...}]
which asset_oracle.py (and the C# test runner) consume.

Stdlib only.  Idempotent: present files/archives with matching sha256 are
not re-downloaded unless --force is given.  A sha256 mismatch is a hard
failure (the partial download is deleted).

Note on GitHub codeload tarballs: the sha256 pins the exact bytes GitHub
served when the entry was recorded.  GitHub does not guarantee tarball
bytes are stable forever; if a hash mismatch ever appears for an archive
entry, re-verify the pinned commit contents before updating the hash.
"""

import argparse
import hashlib
import json
import os
import shutil
import sys
import tarfile
import tempfile
import urllib.request
import zipfile
from pathlib import Path

USER_AGENT = "UsdWasmSharp-test-asset-fetch/1.0"
DEFAULT_CACHE = Path.home() / ".cache" / "usdwasmsharp-test-assets"


def sha256_of(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def human(n):
    for unit in ("B", "KiB", "MiB", "GiB"):
        if n < 1024 or unit == "GiB":
            return f"{n:.1f} {unit}" if unit != "B" else f"{n} B"
        n /= 1024.0


def download(url, dest, expected_sha256, expected_size=None):
    """Download url to dest (atomically), verifying sha256. Hard-fail."""
    dest.parent.mkdir(parents=True, exist_ok=True)
    fd, tmp_name = tempfile.mkstemp(dir=str(dest.parent), suffix=".part")
    tmp = Path(tmp_name)
    try:
        req = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
        h = hashlib.sha256()
        total = 0
        with os.fdopen(fd, "wb") as out, urllib.request.urlopen(req) as resp:
            while True:
                chunk = resp.read(1 << 20)
                if not chunk:
                    break
                out.write(chunk)
                h.update(chunk)
                total += len(chunk)
        digest = h.hexdigest()
        if digest != expected_sha256:
            raise SystemExit(
                f"ERROR: sha256 mismatch for {url}\n"
                f"  expected {expected_sha256}\n  actual   {digest}\n"
                f"  (download discarded; if this is a GitHub codeload "
                f"tarball, verify the pinned commit before updating "
                f"assets.json)")
        if expected_size is not None and total != expected_size:
            raise SystemExit(
                f"ERROR: size mismatch for {url}: expected "
                f"{expected_size}, got {total}")
        os.replace(tmp, dest)
        return total
    except BaseException:
        tmp.unlink(missing_ok=True)
        raise


def safe_member_path(dest_root, member_name, strip_components):
    """Resolve an archive member name inside dest_root, or return None
    for entries that must be skipped (the stripped wrapper dir itself).
    Raises on absolute paths / traversal outside dest_root."""
    parts = [p for p in member_name.replace("\\", "/").split("/")
             if p not in ("", ".")]
    if any(p == ".." for p in parts) or member_name.startswith("/"):
        raise SystemExit(f"ERROR: unsafe archive member path: {member_name!r}")
    parts = parts[strip_components:]
    if not parts:
        return None
    target = dest_root.joinpath(*parts)
    if os.path.commonpath([str(dest_root), str(target)]) != str(dest_root):
        raise SystemExit(f"ERROR: archive member escapes destination: "
                         f"{member_name!r}")
    return target


def extract_archive(archive_path, dest_root, strip_components):
    """Extract tar(.gz/.xz/.bz2) or zip into dest_root (fresh directory)."""
    dest_root.mkdir(parents=True, exist_ok=True)
    name = archive_path.name.lower()
    if name.endswith(".zip"):
        with zipfile.ZipFile(archive_path) as zf:
            for info in zf.infolist():
                target = safe_member_path(dest_root, info.filename,
                                          strip_components)
                if target is None:
                    continue
                if info.is_dir():
                    target.mkdir(parents=True, exist_ok=True)
                    continue
                # Reject symlinks stored in zip entries.
                mode = (info.external_attr >> 16) & 0o170000
                if mode == 0o120000:
                    raise SystemExit(f"ERROR: symlink in archive: "
                                     f"{info.filename!r}")
                target.parent.mkdir(parents=True, exist_ok=True)
                with zf.open(info) as src, open(target, "wb") as out:
                    shutil.copyfileobj(src, out)
    else:
        with tarfile.open(archive_path, "r:*") as tf:
            for member in tf.getmembers():
                target = safe_member_path(dest_root, member.name,
                                          strip_components)
                if target is None:
                    continue
                if member.isdir():
                    target.mkdir(parents=True, exist_ok=True)
                elif member.isfile():
                    target.parent.mkdir(parents=True, exist_ok=True)
                    src = tf.extractfile(member)
                    if src is None:
                        raise SystemExit(f"ERROR: cannot read archive "
                                         f"member {member.name!r}")
                    with src, open(target, "wb") as out:
                        shutil.copyfileobj(src, out)
                else:
                    # Symlinks/hardlinks/devices: never materialize them.
                    raise SystemExit(f"ERROR: non-regular archive member "
                                     f"{member.name!r} (type {member.type!r})")


def asset_total_size(entry):
    if entry["kind"] == "archive":
        return entry["archive"]["sizeBytes"]
    return sum(f["sizeBytes"] for f in entry["files"])


def fetch_archive_entry(entry, cache_dir, force):
    arch = entry["archive"]
    suffix = arch.get("filenameSuffix", ".tar.gz")
    cached = cache_dir / "downloads" / (arch["sha256"] + suffix)
    if force or not cached.exists() or sha256_of(cached) != arch["sha256"]:
        print(f"  downloading {arch['url']}")
        download(arch["url"], cached, arch["sha256"], arch["sizeBytes"])
    else:
        print(f"  archive cached ({human(cached.stat().st_size)}, sha256 ok)")

    dest = cache_dir / "assets" / entry["id"]
    marker = cache_dir / "assets" / (entry["id"] + ".fetch.json")
    want = {"kind": "archive", "sha256": arch["sha256"],
            "stripComponents": arch.get("stripComponents", 0)}
    if (not force and dest.is_dir() and marker.exists()
            and json.loads(marker.read_text()) == want):
        print("  already extracted")
        return dest
    tmp_dest = cache_dir / "assets" / (entry["id"] + ".tmp-extract")
    shutil.rmtree(tmp_dest, ignore_errors=True)
    extract_archive(cached, tmp_dest, arch.get("stripComponents", 0))
    shutil.rmtree(dest, ignore_errors=True)
    os.replace(tmp_dest, dest)
    marker.write_text(json.dumps(want, indent=2) + "\n")
    print("  extracted")
    return dest


def fetch_files_entry(entry, cache_dir, force):
    dest = cache_dir / "assets" / entry["id"]
    base = entry["baseUrl"]
    if not base.endswith("/"):
        base += "/"
    fetched = skipped = 0
    for f in entry["files"]:
        rel = f["path"]
        if rel.startswith("/") or ".." in rel.split("/"):
            raise SystemExit(f"ERROR: unsafe file path in assets.json: {rel!r}")
        target = dest / rel
        if (not force and target.is_file()
                and target.stat().st_size == f["sizeBytes"]
                and sha256_of(target) == f["sha256"]):
            skipped += 1
            continue
        download(base + rel, target, f["sha256"], f["sizeBytes"])
        fetched += 1
    print(f"  files: {fetched} downloaded, {skipped} already present "
          f"(sha256 ok)")
    return dest


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--assets", default=str(Path(__file__).with_name(
        "assets.json")), help="asset declaration file (default: assets.json "
        "next to this script)")
    ap.add_argument("--cache-dir",
                    default=os.environ.get("USDWASM_TEST_ASSET_CACHE")
                    or str(DEFAULT_CACHE),
                    help="cache directory (default: "
                    "$USDWASM_TEST_ASSET_CACHE or "
                    "~/.cache/usdwasmsharp-test-assets)")
    ap.add_argument("--list", action="store_true",
                    help="list declared assets and exit (no download)")
    ap.add_argument("--force", action="store_true",
                    help="re-download and re-extract everything")
    ap.add_argument("--include-restricted", action="store_true",
                    help="also fetch entries marked restricted (NOT open "
                    "source; e.g. Pixar EULA sample assets — personal "
                    "non-commercial testing only, do not redistribute)")
    ap.add_argument("--only", action="append", metavar="ID",
                    help="fetch only this asset id (repeatable)")
    args = ap.parse_args(argv)

    decl = json.loads(Path(args.assets).read_text())
    entries = decl["assets"]
    cache_dir = Path(args.cache_dir).expanduser().resolve()

    selected = []
    for entry in entries:
        if args.only and entry["id"] not in args.only:
            continue
        if entry.get("restricted") and not args.include_restricted:
            print(f"SKIP {entry['id']}: restricted license "
                  f"({entry['license']}); pass --include-restricted to "
                  f"fetch it for personal testing only")
            continue
        selected.append(entry)
    if args.only:
        unknown = set(args.only) - {e["id"] for e in entries}
        if unknown:
            raise SystemExit(f"ERROR: unknown asset id(s): {sorted(unknown)}")

    total = sum(asset_total_size(e) for e in selected)
    print(f"{len(selected)} asset(s), total download "
          f"{human(total)} ({total} bytes), cache: {cache_dir}")
    for entry in selected:
        print(f"- {entry['id']}: {human(asset_total_size(entry))}, "
              f"license {entry['license']}, source {entry['source']}")
        if entry.get("restricted"):
            print("  WARNING: restricted license — NOT open source. "
                  "Personal non-commercial testing only; do not "
                  "redistribute or commit these files.")
    if args.list:
        return 0

    cache_dir.mkdir(parents=True, exist_ok=True)
    resolved = []
    for entry in selected:
        print(f"[{entry['id']}] {human(asset_total_size(entry))}, "
              f"{entry['license']}, {entry['source']}")
        if entry["kind"] == "archive":
            dest = fetch_archive_entry(entry, cache_dir, args.force)
        elif entry["kind"] == "files":
            dest = fetch_files_entry(entry, cache_dir, args.force)
        else:
            raise SystemExit(f"ERROR: unknown kind {entry['kind']!r} "
                             f"for {entry['id']}")
        root = (dest / entry["rootSubpath"]).resolve()
        if not root.is_file():
            raise SystemExit(f"ERROR: root file missing after fetch: {root}")
        print(f"  root: {root}")
        resolved.append({"id": entry["id"], "rootPath": str(root),
                         "license": entry["license"],
                         "source": entry["source"]})

    manifest = cache_dir / "resolved.json"
    manifest.write_text(json.dumps(resolved, indent=2) + "\n")
    print(f"wrote {manifest} ({len(resolved)} asset(s))")
    return 0


if __name__ == "__main__":
    sys.exit(main())
