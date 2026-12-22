#!/usr/bin/env python3
"""Reproducible release packager for ONI Together (Protocol 39).

Builds clean, privacy-sanitized release artifacts into `.local/releases/`
(git-ignored) from a verified mod source directory or friend-kit archive:

  1. ONI_Together-v0.8.1-p39-mod-only.zip
     Pure mod + Windows one-click scripts + docs + SHA256SUMS.txt.
     NO OniMoono binary, NO .pdb, NO .pot, NO 3rd-party QoL mods.

  2. ONI_Together-v0.8.1-p39-steam-workshop/
     Staged folder matching Steam Workshop whitelist (mod assets only).
     Overrides mod.yaml/mod_info.yaml from tools/release/steam_workshop/workshop_mod_override/
     when present. NO .exe, NO .bat, NO .ps1, NO Moono, NO .pdb, NO .pot, NO 3rd-party mods.

  3. ONI_Together-v0.8.1-p39-win-with-moono-local-only.zip  (optional, tagged local-only!)
     Same as mod-only PLUS the unmodified official oni-moono v2026.12.04.01 archive
     and NOTICE-LOCAL-ONLY.txt. NEVER commit or re-upload publicly because oni-moono
     is All Rights Reserved by tigin-backwards.

NOTE ON LICENSING:
  Upstream LICENSE.md (Lyraedan ONI Together License v1.0) permits public source
  hosting, while public distribution of compiled fork binaries requires written
  permission from the upstream maintainer. This script only writes to local
  `.local/releases/` and never uploads or commits artifacts.
"""

from __future__ import annotations

import argparse
import hashlib
import io
import json
import os
import shutil
import sys
import zipfile
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Optional, Tuple

REPO_ROOT = Path(__file__).resolve().parents[2]
TOOLS_RELEASE_DIR = Path(__file__).resolve().parent
WORKSHOP_OVERRIDE_DIR = TOOLS_RELEASE_DIR / "steam_workshop" / "workshop_mod_override"

DEFAULT_SOURCE_ZIP = REPO_ROOT / ".local" / "playtest" / "ONI_Together_friend_kit-7e3eb417.zip"
DEFAULT_STAGING_DIR = REPO_ROOT / ".local" / "staging"
DEFAULT_STAGED_DLL = DEFAULT_STAGING_DIR / "ONI_Together_ServerHold-clean.dll"
DEFAULT_STAGED_MOD_YAML = DEFAULT_STAGING_DIR / "mod.yaml"
DEFAULT_STAGED_MOD_INFO_YAML = DEFAULT_STAGING_DIR / "mod_info.yaml"
DEFAULT_OUT_DIR = REPO_ROOT / ".local" / "releases"

MOD_SLUG = "ONI_Together"
MOD_STATIC_ID = "ONI_Together_ServerHold"
RELEASE_TAG = "v0.8.1-p39"
SOURCE_COMMIT = "7e3eb417+optionb"
PROTOCOL_VERSION = 39
MOD_FOLDER_NAME = "ONI_Together_dev"

DEFAULT_EXPECTED_DLL_SHA256 = "521db1d4f7db4d5aeb98fc13a47f59c449c51fb7d8a87326b85c05aa64a37f89"
MOONO_VERSION = "2026.12.04.01"
MOONO_ZIP_NAME = f"oni-moono-{MOONO_VERSION}-windows-x64.zip"
MOONO_SUMS_NAME = f"oni-moono-{MOONO_VERSION}-windows-x64.SHA256SUMS"
EXPECTED_MOONO_ZIP_SHA256 = "d2c064c3e732b876a59b99aca2d285d6539052fbd962bd9ae8621878e9e19a6e"

LAUNCHER_FILES = [
    "一键启动-专用服务器.bat",
    "一键启动-房主模式.bat",
    "一键更新Mod.bat",
    "start_dedicated_server_wizard.ps1",
    "start_host_listen.ps1",
]

ALLOWED_MOD_TOP_FILES = {"ONI_Together.dll", "mod.yaml", "mod_info.yaml"}
ALLOWED_MOD_SUBDIRS = ("assets/", "translations/", "worldgen/")
FORBIDDEN_SUFFIXES = (".pdb", ".pot", ".bak", ".tmp", ".log", ".afphoto", ".afphoto~lock~", ".mo")
FORBIDDEN_SUBSTRINGS = (
    "assembly-csharp",
    "unityengine",
    "dgsm",
    "betterinfocards",
    "biggercamerazoomout",
    "blueprints",
    "player_key.txt",
    "panel_config.json",
    "dedicated_server.json",
    "initial_password.txt",
)

WORKSHOP_FORBIDDEN_SUFFIXES = FORBIDDEN_SUFFIXES + (".exe", ".bat", ".cmd", ".ps1", ".sh", ".zip")

MOONO_LOCAL_ONLY_NOTICE = """NOTICE — LOCAL / PRIVATE OFFLINE USE ONLY
========================================

This directory contains the unmodified official Windows release of oni-moono:
  File   : {zip_name}
  Version: v{version}
  SHA-256: {sha256}
  Source : https://github.com/tigin-backwards/oni-moono/releases/tag/v{version}
  Steam  : https://steamcommunity.com/sharedfiles/filedetails/?id=3837112063

oni-moono is unofficial and Copyright / All Rights Reserved by tigin-backwards.
Do NOT commit these files to Git or re-upload them to public GitHub Releases,
Steam Workshop, or other public distribution channels.
""".format(zip_name=MOONO_ZIP_NAME, version=MOONO_VERSION, sha256=EXPECTED_MOONO_ZIP_SHA256)

FALLBACK_README = f"""# {MOD_SLUG} {RELEASE_TAG} (Protocol {PROTOCOL_VERSION})

纯净 Mod 发布包（不含任何第三方 QoL Mod，不含 `.pdb` 调试符号）。

## 快速启动
- **专用服务器模式**：双击 `一键启动-专用服务器.bat`
- **房主模式（边玩边开房）**：双击 `一键启动-房主模式.bat`
- **更新本地 Mod**：双击 `一键更新Mod.bat`

## Moono 加速引擎说明
- 本 Mod 不强依赖 Moono，支持 **原版 Unity Mono <-> Moono 跨运行时互通**。
- 安装脚本可自动从官方 GitHub Release 下载未修改的 `oni-moono v{MOONO_VERSION}` 并校验 SHA-256，
  同时自动写入联机安全 `settings.json`（UTF-8 无 BOM，关闭 8 项高风险 `gameTweaks` 并设置 `"sandbox": "off"`）。
- 如需离线安装，请将官方 `{MOONO_ZIP_NAME}` 放入本目录 `oni-moono\\` 子目录后运行脚本（或传入 `-MoonoZip`）。
"""


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest().lower()


def is_allowed_mod_relpath(rel_posix: str) -> bool:
    rel_lower = rel_posix.lower()
    if any(rel_lower.endswith(sfx) for sfx in FORBIDDEN_SUFFIXES):
        return False
    if any(tok in rel_lower for tok in FORBIDDEN_SUBSTRINGS):
        return False
    if rel_posix in ALLOWED_MOD_TOP_FILES:
        return True
    return rel_posix.startswith(ALLOWED_MOD_SUBDIRS)


def assert_clean_package_entries(entries: Dict[str, bytes], is_workshop: bool, label: str) -> None:
    forbidden_sfx = WORKSHOP_FORBIDDEN_SUFFIXES if is_workshop else FORBIDDEN_SUFFIXES
    for rel, data in sorted(entries.items()):
        rel_lower = rel.lower()
        for sfx in forbidden_sfx:
            if rel_lower.endswith(sfx):
                raise RuntimeError(f"[{label}] Forbidden extension in output: {rel}")
        # Allow oni-moono/ only in the explicitly tagged local-only archive.
        if is_workshop and ("oni-moono" in rel_lower or "onimoono" in rel_lower):
            raise RuntimeError(f"[{label}] Forbidden Moono file in Steam Workshop staging: {rel}")
        if rel_lower.endswith(".dll") and Path(rel).name.lower() != "oni_together.dll":
            raise RuntimeError(f"[{label}] Unexpected DLL in output: {rel}")
        if any(tok in rel_lower for tok in FORBIDDEN_SUBSTRINGS):
            raise RuntimeError(f"[{label}] Forbidden file name in output: {rel}")
        if rel.endswith(".json"):
            if data.startswith(b"\xef\xbb\xbf"):
                raise RuntimeError(f"[{label}] JSON file must be UTF-8 without BOM: {rel}")


def load_mod_files_from_zip(source_zip: Path) -> Dict[str, bytes]:
    prefix = f"{MOD_FOLDER_NAME}/"
    result: Dict[str, bytes] = {}
    with zipfile.ZipFile(source_zip, "r") as zf:
        for info in zf.infolist():
            if info.is_dir():
                continue
            name = info.filename.replace("\\", "/")
            if not name.startswith(prefix):
                continue
            rel = name[len(prefix):]
            if not rel or not is_allowed_mod_relpath(rel):
                continue
            result[rel] = zf.read(info)
    return result


def load_mod_files_from_dir(mod_dir: Path) -> Dict[str, bytes]:
    result: Dict[str, bytes] = {}
    for path in sorted(mod_dir.rglob("*")):
        if not path.is_file():
            continue
        rel = path.relative_to(mod_dir).as_posix()
        if not is_allowed_mod_relpath(rel):
            continue
        result[rel] = path.read_bytes()
    return result


def load_moono_from_zip(source_zip: Path) -> Tuple[bytes, bytes]:
    zip_entry = f"oni-moono/{MOONO_ZIP_NAME}"
    sums_entry = f"oni-moono/{MOONO_SUMS_NAME}"
    with zipfile.ZipFile(source_zip, "r") as zf:
        names = set(n.replace("\\", "/") for n in zf.namelist())
        if zip_entry not in names or sums_entry not in names:
            raise RuntimeError(f"Moono entries missing in {source_zip}: expected {zip_entry} and {sums_entry}")
        moono_bytes = zf.read(zip_entry)
        sums_bytes = zf.read(sums_entry)
    actual_hash = sha256_bytes(moono_bytes)
    if actual_hash != EXPECTED_MOONO_ZIP_SHA256:
        raise RuntimeError(
            f"Moono archive SHA-256 mismatch: {actual_hash} != {EXPECTED_MOONO_ZIP_SHA256}"
        )
    return moono_bytes, sums_bytes


def format_sha256sums(entries: Dict[str, bytes]) -> bytes:
    lines = [f"{sha256_bytes(entries[k])}  {k}" for k in sorted(entries.keys())]
    return ("\n".join(lines) + "\n").encode("utf-8")


def write_reproducible_zip(dest: Path, entries: Dict[str, bytes]) -> Tuple[int, str]:
    dest.parent.mkdir(parents=True, exist_ok=True)
    fixed_dt = (2026, 12, 22, 0, 0, 0)
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
        for rel in sorted(entries.keys()):
            zi = zipfile.ZipInfo(rel, date_time=fixed_dt)
            zi.compress_type = zipfile.ZIP_DEFLATED
            zi.external_attr = 0o644 << 16
            # Avoid double-compressing the nested Moono zip archive.
            if rel.lower().endswith(".zip"):
                zi.compress_type = zipfile.ZIP_STORED
            zf.writestr(zi, entries[rel])
    raw = buf.getvalue()
    dest.write_bytes(raw)
    return len(raw), sha256_bytes(raw)


def write_staged_dir(dest_dir: Path, entries: Dict[str, bytes]) -> None:
    if dest_dir.exists():
        shutil.rmtree(dest_dir)
    dest_dir.mkdir(parents=True, exist_ok=True)
    for rel, data in sorted(entries.items()):
        target = dest_dir / rel
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)


def read_doc_or_fallback(candidates: List[Path], fallback_text: Optional[str]) -> Optional[bytes]:
    for cand in candidates:
        if cand.is_file():
            return cand.read_bytes()
    return fallback_text.encode("utf-8") if fallback_text is not None else None


def build_common_kit_entries(mod_files: Dict[str, bytes]) -> Dict[str, bytes]:
    entries: Dict[str, bytes] = {}
    for rel, data in mod_files.items():
        entries[f"{MOD_FOLDER_NAME}/{rel}"] = data

    for name in LAUNCHER_FILES:
        src = TOOLS_RELEASE_DIR / name
        if not src.is_file():
            raise RuntimeError(f"Missing launcher file: {src}")
        entries[name] = src.read_bytes()

    readme_bytes = read_doc_or_fallback(
        [REPO_ROOT / "docs" / "release" / "WINDOWS_HOSTING_GUIDE.md", REPO_ROOT / "README.md"],
        FALLBACK_README,
    )
    if readme_bytes:
        entries["README.md"] = readme_bytes

    agent_bytes = read_doc_or_fallback(
        [REPO_ROOT / "docs" / "release" / "AGENT_INSTALL.md"],
        None,
    )
    if agent_bytes:
        entries["AGENT_INSTALL.md"] = agent_bytes

    license_path = REPO_ROOT / "LICENSE.md"
    if not license_path.is_file():
        license_path = REPO_ROOT / "License.md"
    if license_path.is_file():
        entries["LICENSE.md"] = license_path.read_bytes()

    return entries


def build_workshop_entries(mod_files: Dict[str, bytes]) -> Dict[str, bytes]:
    entries = dict(mod_files)
    if WORKSHOP_OVERRIDE_DIR.is_dir():
        for fname in ("mod.yaml", "mod_info.yaml"):
            override = WORKSHOP_OVERRIDE_DIR / fname
            if override.is_file():
                entries[fname] = override.read_bytes()
    return entries


def assert_dll_has_no_build_paths(dll_bytes: bytes) -> None:
    forbidden_tokens = ("/home/", "oni-build", "oni-verify")
    for tok in forbidden_tokens:
        if tok.encode("utf-8") in dll_bytes or tok.encode("utf-16le") in dll_bytes or tok.encode("utf-16le") in dll_bytes[1:]:
            raise RuntimeError(f"ONI_Together.dll still embeds build-host path token '{tok}' (rebuild with <PathMap>!).")


def main() -> int:
    parser = argparse.ArgumentParser(description="Build clean ONI Together release artifacts.")
    parser.add_argument("--source-zip", type=Path, default=DEFAULT_SOURCE_ZIP, help="Source friend-kit zip.")
    parser.add_argument("--mod-dir", type=Path, default=None, help="Optional unpacked ONI_Together_dev directory.")
    parser.add_argument("--dll-override", type=Path, default=None, help="Clean rebuilt ONI_Together.dll override.")
    parser.add_argument("--mod-yaml-override", type=Path, default=None, help="Override mod.yaml for kit/workshop.")
    parser.add_argument("--mod-info-override", type=Path, default=None, help="Override mod_info.yaml for kit/workshop.")
    parser.add_argument("--out-dir", type=Path, default=DEFAULT_OUT_DIR, help="Output directory (.local/releases).")
    parser.add_argument("--expected-dll-sha256", default=DEFAULT_EXPECTED_DLL_SHA256)
    parser.add_argument("--allow-legacy-dll-paths", action="store_true", help="Skip <PathMap> leak check.")
    parser.add_argument("--moono-zip", type=Path, default=None, help="Optional standalone official Moono zip.")
    parser.add_argument("--moono-sums", type=Path, default=None, help="Optional standalone Moono SHA256SUMS file.")
    parser.add_argument("--skip-local-moono", action="store_true", help="Skip building *-win-with-moono-local-only.zip.")
    parser.add_argument("--check-only", action="store_true", help="Validate inputs without writing outputs.")
    args = parser.parse_args()

    if args.mod_dir is not None:
        if not args.mod_dir.is_dir():
            print(f"ERROR: --mod-dir does not exist: {args.mod_dir}", file=sys.stderr)
            return 2
        mod_files = load_mod_files_from_dir(args.mod_dir)
        source_desc = str(args.mod_dir)
    else:
        if not args.source_zip.is_file():
            print(f"ERROR: --source-zip does not exist: {args.source_zip}", file=sys.stderr)
            return 2
        mod_files = load_mod_files_from_zip(args.source_zip)
        source_desc = str(args.source_zip)

    dll_override = args.dll_override if args.dll_override is not None else (DEFAULT_STAGED_DLL if args.mod_dir is None and DEFAULT_STAGED_DLL.is_file() else None)
    if dll_override is not None:
        if not dll_override.is_file():
            print(f"ERROR: --dll-override does not exist: {dll_override}", file=sys.stderr)
            return 2
        mod_files["ONI_Together.dll"] = dll_override.read_bytes()
        source_desc = f"{source_desc} + {dll_override}"

    mod_yaml_ov = args.mod_yaml_override if args.mod_yaml_override is not None else (DEFAULT_STAGED_MOD_YAML if args.mod_dir is None and DEFAULT_STAGED_MOD_YAML.is_file() else None)
    if mod_yaml_ov is not None:
        mod_files["mod.yaml"] = mod_yaml_ov.read_bytes()

    mod_info_ov = args.mod_info_override if args.mod_info_override is not None else (DEFAULT_STAGED_MOD_INFO_YAML if args.mod_dir is None and DEFAULT_STAGED_MOD_INFO_YAML.is_file() else None)
    if mod_info_ov is not None:
        mod_files["mod_info.yaml"] = mod_info_ov.read_bytes()

    if "ONI_Together.dll" not in mod_files:
        print("ERROR: ONI_Together.dll missing from mod source.", file=sys.stderr)
        return 2
    for required in ("mod.yaml", "mod_info.yaml"):
        if required not in mod_files:
            print(f"ERROR: {required} missing from mod source.", file=sys.stderr)
            return 2

    dll_sha = sha256_bytes(mod_files["ONI_Together.dll"])
    if args.expected_dll_sha256 and dll_sha != args.expected_dll_sha256.lower():
        print(
            f"ERROR: ONI_Together.dll SHA-256 mismatch: {dll_sha} != {args.expected_dll_sha256.lower()}",
            file=sys.stderr,
        )
        return 2
    if not args.allow_legacy_dll_paths:
        assert_dll_has_no_build_paths(mod_files["ONI_Together.dll"])

    mod_only_entries = build_common_kit_entries(mod_files)
    mod_only_entries["SHA256SUMS.txt"] = format_sha256sums(mod_only_entries)
    assert_clean_package_entries(mod_only_entries, is_workshop=False, label="mod-only")

    workshop_entries = build_workshop_entries(mod_files)
    assert_clean_package_entries(workshop_entries, is_workshop=True, label="steam-workshop")

    local_moono_entries: Optional[Dict[str, bytes]] = None
    if not args.skip_local_moono:
        if args.moono_zip is not None:
            moono_bytes = args.moono_zip.read_bytes()
            if sha256_bytes(moono_bytes) != EXPECTED_MOONO_ZIP_SHA256:
                raise RuntimeError(f"Moono zip SHA-256 mismatch: {sha256_bytes(moono_bytes)}")
            sums_bytes = args.moono_sums.read_bytes() if args.moono_sums else b""
        elif args.source_zip.is_file():
            moono_bytes, sums_bytes = load_moono_from_zip(args.source_zip)
        else:
            raise RuntimeError("No Moono archive source found; pass --moono-zip or --skip-local-moono.")

        local_moono_entries = build_common_kit_entries(mod_files)
        local_moono_entries[f"oni-moono/{MOONO_ZIP_NAME}"] = moono_bytes
        if sums_bytes:
            local_moono_entries[f"oni-moono/{MOONO_SUMS_NAME}"] = sums_bytes
        local_moono_entries["oni-moono/NOTICE-LOCAL-ONLY.txt"] = MOONO_LOCAL_ONLY_NOTICE.encode("utf-8")
        local_moono_entries["SHA256SUMS.txt"] = format_sha256sums(local_moono_entries)
        assert_clean_package_entries(local_moono_entries, is_workshop=False, label="win-with-moono-local-only")

    if args.check_only:
        print(f"CHECK_OK dll_sha256={dll_sha} mod_entries={len(mod_files)} workshop_entries={len(workshop_entries)}")
        return 0

    out_dir: Path = args.out_dir
    out_dir.mkdir(parents=True, exist_ok=True)

    mod_only_zip = out_dir / f"{MOD_SLUG}-{RELEASE_TAG}-mod-only.zip"
    mod_only_size, mod_only_sha = write_reproducible_zip(mod_only_zip, mod_only_entries)

    workshop_dir = out_dir / f"{MOD_SLUG}-{RELEASE_TAG}-steam-workshop"
    write_staged_dir(workshop_dir, workshop_entries)

    manifest = {
        "modSlug": MOD_SLUG,
        "staticId": MOD_STATIC_ID,
        "releaseTag": RELEASE_TAG,
        "sourceCommit": SOURCE_COMMIT,
        "protocolVersion": PROTOCOL_VERSION,
        "builtAtUtc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "dllSha256": dll_sha,
        "dllBytes": len(mod_files["ONI_Together.dll"]),
        "pathMapClean": not args.allow_legacy_dll_paths,
        "moonoVersion": MOONO_VERSION,
        "moonoZipSha256": EXPECTED_MOONO_ZIP_SHA256,
        "complianceNotes": {
            "upstreamLicense": "Lyraedan ONI Together License v1.0 (compiled fork redistribution requires written permission)",
            "moonoLicense": "All Rights Reserved by tigin-backwards (do NOT commit/re-upload oni-moono publicly)",
            "thirdPartyModsBundled": [],
            "pdbIncluded": False,
        },
        "artifacts": {
            "modOnlyZip": {
                "filename": mod_only_zip.name,
                "bytes": mod_only_size,
                "sha256": mod_only_sha,
                "entries": len(mod_only_entries),
            },
            "steamWorkshopDir": {
                "dirname": workshop_dir.name,
                "entries": len(workshop_entries),
                "files": {k: sha256_bytes(v) for k, v in sorted(workshop_entries.items())},
            },
        },
    }

    if local_moono_entries is not None:
        moono_out_zip = out_dir / f"{MOD_SLUG}-{RELEASE_TAG}-win-with-moono-local-only.zip"
        moono_out_size, moono_out_sha = write_reproducible_zip(moono_out_zip, local_moono_entries)
        manifest["artifacts"]["winWithMoonoLocalOnlyZip"] = {
            "filename": moono_out_zip.name,
            "bytes": moono_out_size,
            "sha256": moono_out_sha,
            "entries": len(local_moono_entries),
            "localOnly": True,
        }

    manifest_path = out_dir / "RELEASE_MANIFEST.json"
    manifest_path.write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    print(f"BUILT_FROM={source_desc}")
    print(f"DLL_SHA256={dll_sha}")
    print(f"MOD_ONLY={mod_only_zip} bytes={mod_only_size} sha256={mod_only_sha} entries={len(mod_only_entries)}")
    print(f"WORKSHOP={workshop_dir} entries={len(workshop_entries)}")
    if local_moono_entries is not None:
        info = manifest["artifacts"]["winWithMoonoLocalOnlyZip"]
        print(
            f"LOCAL_ONLY_MOONO={out_dir / info['filename']} bytes={info['bytes']} "
            f"sha256={info['sha256']} entries={info['entries']}"
        )
    print(f"MANIFEST={manifest_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
