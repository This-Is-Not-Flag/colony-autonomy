"""Pre-installation APK identity, artifact digest, and signing certificate verification.

Enforces fail-closed verification before `adb install`:
1. Regular non-symlink APK file and exact streaming `sha256:<64-hex>` match against a trusted
   build manifest (`<LAB_HOME>/staging/<pkg>-build-manifest.json`) or explicit trusted digest.
2. Direct binary inspection of the APK's compiled `AndroidManifest.xml` (`AXML` `0x00080003`) to
   extract the real `manifest/@package` application ID (with optional `aapt2 dump packagename`
   cross-check), ensuring it belongs strictly to the isolated CA Device Lab package namespace.
3. Extraction of the signer's X.509 DER certificate SHA-256 fingerprint from the APK Signature
   Block v2/v3 (`APK Sig Block 42`), paired with `apksigner verify --print-certs` cryptographic
   signature verification when `apksigner` is available or required.
"""

from __future__ import annotations

import hashlib
import json
import os
from pathlib import Path
import re
import struct
import zipfile
from typing import Any

from .command_runner import CommandRunner, SubprocessRunner
from .integrity import sha256_file
from .models import validate_test_package

RES_XML_TYPE = 0x0003
RES_STRING_POOL_TYPE = 0x0001
RES_XML_START_ELEMENT_TYPE = 0x0102
UTF8_FLAG = 0x0100
TYPE_STRING = 0x03
NO_ENTRY = 0xFFFFFFFF

APK_SIG_BLOCK_MAGIC = b"APK Sig Block 42"
APK_SIG_SCHEME_V2_ID = 0x7109871A
APK_SIG_SCHEME_V3_ID = 0xF05368C0
ZIP_EOCD_SIGNATURE = 0x06054B50

SHA256_PREFIXED_RE = re.compile(r"^sha256:([0-9a-f]{64})$")
HEX64_RE = re.compile(r"^[0-9a-f]{64}$")
APKSIGNER_CERT_SHA256_RE = re.compile(
    r"Signer\s+#\d+\s+certificate\s+SHA-256\s+digest:\s*([0-9a-fA-F]{64})",
    re.IGNORECASE,
)
AAPT2_BADGING_PKG_RE = re.compile(r"package:\s+name='([^']+)'")
KEYTOOL_CERT_SHA256_RE = re.compile(
    r"\bSHA256:\s*((?:[0-9A-Fa-f]{2}:){31}[0-9A-Fa-f]{2})\b"
)

# Known default Android SDK debug certificate CN=Android Debug common test marker check
UNTRUSTED_CERT_DIGESTS: frozenset[str] = frozenset(
    {
        "sha256:" + ("0" * 64),
    }
)


def normalize_sha256_digest(raw: str, *, label: str) -> str:
    """Normalize a `sha256:<64-hex>` or `<64-hex>` string to `sha256:<lowercase-64-hex>`."""
    cleaned = raw.strip().lower()
    m_pref = SHA256_PREFIXED_RE.fullmatch(cleaned)
    if m_pref:
        return f"sha256:{m_pref.group(1)}"
    if HEX64_RE.fullmatch(cleaned):
        return f"sha256:{cleaned}"
    raise ValueError(f"Invalid {label} SHA-256 digest format: {raw!r}.")


def _decode_axml_utf8_len(data: bytes, pos: int) -> tuple[int, int]:
    if pos >= len(data):
        raise ValueError("Truncated AXML UTF-8 length.")
    first = data[pos]
    if first & 0x80:
        if pos + 1 >= len(data):
            raise ValueError("Truncated 2-byte AXML UTF-8 length.")
        return ((first & 0x7F) << 8) | data[pos + 1], pos + 2
    return first, pos + 1


def _decode_axml_utf16_len(data: bytes, pos: int) -> tuple[int, int]:
    if pos + 2 > len(data):
        raise ValueError("Truncated AXML UTF-16 length.")
    (first,) = struct.unpack_from("<H", data, pos)
    if first & 0x8000:
        if pos + 4 > len(data):
            raise ValueError("Truncated 4-byte AXML UTF-16 length.")
        (second,) = struct.unpack_from("<H", data, pos + 2)
        return ((first & 0x7FFF) << 16) | second, pos + 4
    return first, pos + 2


def _parse_axml_string_pool(data: bytes, chunk_offset: int, header_size: int, chunk_size: int) -> list[str]:
    if header_size < 28 or chunk_offset + 28 > len(data) or chunk_offset + chunk_size > len(data):
        raise ValueError("Malformed AXML ResStringPool header.")
    (
        _ctype,
        _hsize,
        _csize,
        string_count,
        _style_count,
        flags,
        strings_start,
        _styles_start,
    ) = struct.unpack_from("<HHIIIIII", data, chunk_offset)

    if string_count > 200_000:
        raise ValueError(f"Excessive AXML string pool count ({string_count}).")

    offsets_pos = chunk_offset + header_size
    if offsets_pos + string_count * 4 > chunk_offset + chunk_size:
        raise ValueError("AXML string offsets exceed chunk boundary.")

    is_utf8 = bool(flags & UTF8_FLAG)
    pool_base = chunk_offset + strings_start
    chunk_end = chunk_offset + chunk_size
    strings: list[str] = []

    for idx in range(string_count):
        (rel_off,) = struct.unpack_from("<I", data, offsets_pos + idx * 4)
        pos = pool_base + rel_off
        if pos < pool_base or pos >= chunk_end:
            raise ValueError(f"AXML string #{idx} offset out of bounds.")
        if is_utf8:
            _u16_len, pos = _decode_axml_utf8_len(data, pos)
            byte_len, pos = _decode_axml_utf8_len(data, pos)
            if pos + byte_len > chunk_end:
                raise ValueError(f"AXML UTF-8 string #{idx} exceeds chunk boundary.")
            strings.append(data[pos : pos + byte_len].decode("utf-8", errors="strict"))
        else:
            char_len, pos = _decode_axml_utf16_len(data, pos)
            byte_len = char_len * 2
            if pos + byte_len > chunk_end:
                raise ValueError(f"AXML UTF-16 string #{idx} exceeds chunk boundary.")
            strings.append(data[pos : pos + byte_len].decode("utf-16le", errors="strict"))
    return strings


def extract_apk_manifest_package(apk_path: Path) -> str:
    """Extract `manifest/@package` directly from an APK's binary `AndroidManifest.xml`."""
    if not apk_path.is_file() or apk_path.is_symlink():
        raise ValueError("APK path must be an existing non-symlink file.")

    try:
        with zipfile.ZipFile(apk_path, "r") as zf:
            if "AndroidManifest.xml" not in zf.namelist():
                raise ValueError("APK archive is missing AndroidManifest.xml.")
            info = zf.getinfo("AndroidManifest.xml")
            if info.file_size <= 0 or info.file_size > 16 * 1024 * 1024:
                raise ValueError(f"Unexpected AndroidManifest.xml size ({info.file_size} bytes).")
            data = zf.read("AndroidManifest.xml")
    except zipfile.BadZipFile as exc:
        raise ValueError(f"APK is not a valid ZIP archive: {exc}") from exc

    if len(data) < 8:
        raise ValueError("AndroidManifest.xml is too short to be valid AXML.")

    xml_type, xml_header_size, xml_total_size = struct.unpack_from("<HHI", data, 0)
    if xml_type != RES_XML_TYPE or xml_header_size < 8 or xml_total_size > len(data):
        raise ValueError(
            "AndroidManifest.xml is not compiled Android binary XML (RES_XML_TYPE 0x0003 required)."
        )

    strings: list[str] | None = None
    offset = xml_header_size
    while offset + 8 <= xml_total_size:
        chunk_type, chunk_header_size, chunk_size = struct.unpack_from("<HHI", data, offset)
        if chunk_header_size < 8 or chunk_size < chunk_header_size or offset + chunk_size > xml_total_size:
            raise ValueError("Corrupted AXML chunk boundary inside AndroidManifest.xml.")

        if chunk_type == RES_STRING_POOL_TYPE:
            strings = _parse_axml_string_pool(data, offset, chunk_header_size, chunk_size)
        elif chunk_type == RES_XML_START_ELEMENT_TYPE:
            if strings is None:
                raise ValueError("AXML start-element encountered before string pool.")
            ext_off = offset + chunk_header_size
            if ext_off + 20 > offset + chunk_size:
                raise ValueError("Truncated AXML start-element attribute header.")
            (
                _elem_ns,
                elem_name_idx,
                attr_start,
                attr_size,
                attr_count,
                _id_idx,
                _cls_idx,
                _style_idx,
            ) = struct.unpack_from("<IIHHHHHH", data, ext_off)
            if elem_name_idx >= len(strings):
                raise ValueError("AXML element name index out of bounds.")
            if strings[elem_name_idx] == "manifest":
                if attr_size < 20:
                    raise ValueError("Malformed AXML attribute entry size.")
                for i in range(attr_count):
                    a_off = ext_off + attr_start + i * attr_size
                    if a_off + 20 > offset + chunk_size:
                        raise ValueError("AXML attribute table exceeds element chunk.")
                    (
                        attr_ns,
                        attr_name_idx,
                        attr_raw_val,
                        _typed_size,
                        _res0,
                        typed_type,
                        typed_data,
                    ) = struct.unpack_from("<IIIHBBI", data, a_off)
                    if attr_name_idx >= len(strings):
                        raise ValueError("AXML attribute name index out of bounds.")
                    if strings[attr_name_idx] == "package" and attr_ns == NO_ENTRY:
                        if attr_raw_val != NO_ENTRY:
                            if attr_raw_val >= len(strings):
                                raise ValueError("AXML package raw string index out of bounds.")
                            pkg = strings[attr_raw_val].strip()
                        elif typed_type == TYPE_STRING:
                            if typed_data >= len(strings):
                                raise ValueError("AXML package typed string index out of bounds.")
                            pkg = strings[typed_data].strip()
                        else:
                            raise ValueError("AXML manifest/@package attribute is not a string.")
                        if not pkg:
                            raise ValueError("AXML manifest/@package attribute is empty.")
                        return pkg
                raise ValueError("AXML <manifest> element is missing a 'package' attribute.")

        offset += chunk_size

    raise ValueError("No <manifest> element found in AndroidManifest.xml.")


def _read_len_prefixed(buf: bytes, pos: int, end: int, label: str) -> tuple[bytes, int]:
    if pos + 4 > end:
        raise ValueError(f"Truncated length prefix while reading {label}.")
    (length,) = struct.unpack_from("<I", buf, pos)
    pos += 4
    if pos + length > end:
        raise ValueError(f"Length-prefixed {label} ({length} bytes) exceeds container bounds.")
    return buf[pos : pos + length], pos + length


def _find_zip_central_directory_offset(data: bytes) -> int:
    max_comment = 65535
    min_eocd_pos = max(0, len(data) - (22 + max_comment))
    found_eocd: int | None = None
    for pos in range(len(data) - 22, min_eocd_pos - 1, -1):
        (sig,) = struct.unpack_from("<I", data, pos)
        if sig == ZIP_EOCD_SIGNATURE:
            (comment_len,) = struct.unpack_from("<H", data, pos + 20)
            if pos + 22 + comment_len == len(data):
                found_eocd = pos
                break
    if found_eocd is None:
        raise ValueError("APK ZIP End-of-Central-Directory (EOCD) record not found.")
    (_disk, _cd_disk, _entries_disk, _entries_total, _cd_size, cd_offset) = struct.unpack_from(
        "<HHHHII", data, found_eocd + 4
    )
    if cd_offset == 0xFFFFFFFF or cd_offset >= found_eocd:
        raise ValueError("Unsupported ZIP64 or invalid Central Directory offset in APK.")
    return int(cd_offset)


def _extract_certs_from_v2_or_v3_block(scheme_block: bytes) -> list[str]:
    signers_blob, _ = _read_len_prefixed(scheme_block, 0, len(scheme_block), "signers")
    pos = 0
    digests: list[str] = []
    while pos < len(signers_blob):
        signer, pos = _read_len_prefixed(signers_blob, pos, len(signers_blob), "signer")
        signed_data, _ = _read_len_prefixed(signer, 0, len(signer), "signed_data")
        _content_digests, s_pos = _read_len_prefixed(signed_data, 0, len(signed_data), "digests")
        certs_blob, _ = _read_len_prefixed(signed_data, s_pos, len(signed_data), "certificates")
        if not certs_blob:
            raise ValueError("APK signer block contains zero X.509 certificates.")
        first_cert_der, _ = _read_len_prefixed(certs_blob, 0, len(certs_blob), "certificate")
        if len(first_cert_der) < 32 or first_cert_der[0] != 0x30:
            raise ValueError("APK signer certificate is not a valid ASN.1 DER X.509 SEQUENCE.")
        cert_sha = f"sha256:{hashlib.sha256(first_cert_der).hexdigest()}"
        digests.append(cert_sha)
    if not digests:
        raise ValueError("APK Signature Block contained zero signers.")
    return digests


def extract_apk_signing_cert_sha256s(apk_path: Path) -> list[str]:
    """Extract signer leaf X.509 certificate SHA-256 digest(s) from APK Signature Scheme v2/v3."""
    if not apk_path.is_file() or apk_path.is_symlink():
        raise ValueError("APK path must be an existing non-symlink file.")
    size = apk_path.stat().st_size
    if size < 64 or size > 512 * 1024 * 1024:
        raise ValueError(f"APK size {size} bytes is outside supported verification bounds.")
    data = apk_path.read_bytes()
    cd_offset = _find_zip_central_directory_offset(data)
    if cd_offset < 32:
        raise ValueError("APK is unsigned (no room for APK Signing Block before Central Directory).")

    footer_offset = cd_offset - 24
    (block_size_footer,) = struct.unpack_from("<Q", data, footer_offset)
    magic = data[footer_offset + 8 : cd_offset]
    if magic != APK_SIG_BLOCK_MAGIC:
        raise ValueError("APK is unsigned or missing APK Signature Scheme v2/v3 block ('APK Sig Block 42').")

    if block_size_footer < 24 or block_size_footer > cd_offset - 8:
        raise ValueError("Invalid APK Signing Block size in footer.")
    block_start = cd_offset - 8 - int(block_size_footer)
    (block_size_header,) = struct.unpack_from("<Q", data, block_start)
    if block_size_header != block_size_footer:
        raise ValueError("APK Signing Block header/footer size mismatch.")

    pairs_pos = block_start + 8
    pairs_end = footer_offset
    scheme_blocks: dict[int, bytes] = {}
    while pairs_pos < pairs_end:
        if pairs_pos + 12 > pairs_end:
            raise ValueError("Truncated ID-value pair inside APK Signing Block.")
        (pair_len,) = struct.unpack_from("<Q", data, pairs_pos)
        pairs_pos += 8
        if pair_len < 4 or pairs_pos + pair_len > pairs_end:
            raise ValueError("APK Signing Block pair length exceeds block bounds.")
        (pair_id,) = struct.unpack_from("<I", data, pairs_pos)
        pair_val = data[pairs_pos + 4 : pairs_pos + int(pair_len)]
        if pair_id in (APK_SIG_SCHEME_V2_ID, APK_SIG_SCHEME_V3_ID):
            scheme_blocks[pair_id] = pair_val
        pairs_pos += int(pair_len)

    if APK_SIG_SCHEME_V3_ID in scheme_blocks:
        certs = _extract_certs_from_v2_or_v3_block(scheme_blocks[APK_SIG_SCHEME_V3_ID])
        if APK_SIG_SCHEME_V2_ID in scheme_blocks:
            v2_certs = _extract_certs_from_v2_or_v3_block(scheme_blocks[APK_SIG_SCHEME_V2_ID])
            if v2_certs != certs:
                raise ValueError("APK Signature Scheme v2 and v3 signer certificates disagree.")
        return certs
    if APK_SIG_SCHEME_V2_ID in scheme_blocks:
        return _extract_certs_from_v2_or_v3_block(scheme_blocks[APK_SIG_SCHEME_V2_ID])

    raise ValueError("APK Signing Block contains neither v2 (0x7109871a) nor v3 (0xf05368c0) signature.")


def resolve_pinned_sdk_tools(deps_dir: Path) -> dict[str, Path | None]:
    """Locate pinned Port17 SDK build-tools (`34.0.0`) and Temurin JDK (`11.0.14.1+1`) binaries."""
    bt_dir = deps_dir / "android-sdk" / "build-tools" / "34.0.0"
    jdk_bin = deps_dir / "jdk-11.0.14.1+1" / "bin"
    apksigner_candidates = [bt_dir / ("apksigner.bat" if os.name == "nt" else "apksigner"), bt_dir / "apksigner"]
    aapt2_candidates = [bt_dir / ("aapt2.exe" if os.name == "nt" else "aapt2"), bt_dir / "aapt2"]
    keytool_candidates = [jdk_bin / ("keytool.exe" if os.name == "nt" else "keytool"), jdk_bin / "keytool"]

    def _first_file(cands: list[Path]) -> Path | None:
        for p in cands:
            if p.is_file() and not p.is_symlink():
                return p
        return None

    return {
        "apksigner": _first_file(apksigner_candidates),
        "aapt2": _first_file(aapt2_candidates),
        "keytool": _first_file(keytool_candidates),
    }


def extract_keystore_cert_sha256(
    keystore_path: Path,
    *,
    keytool_binary: Path,
    ks_pass_env: str = "PORT17_KS_PASS",
    alias: str = "port",
    runner: CommandRunner | None = None,
) -> str:
    """Read the trusted signing certificate SHA-256 directly from the dedicated lab keystore via `keytool`.

    Never passes secret values on the command line (`-storepass:env <VAR>` only).
    """
    if not keystore_path.is_file() or keystore_path.is_symlink():
        raise FileNotFoundError("Dedicated lab signing keystore file does not exist or is a symlink.")
    if not keytool_binary.is_file() or keytool_binary.is_symlink():
        raise FileNotFoundError("Pinned JDK keytool binary does not exist.")
    if not os.environ.get(ks_pass_env):
        raise PermissionError(f"{ks_pass_env} environment variable must be set to inspect lab keystore certificate.")

    cmd_runner = runner or SubprocessRunner()
    res = cmd_runner.run(
        [
            str(keytool_binary),
            "-list",
            "-v",
            "-keystore",
            str(keystore_path),
            "-alias",
            alias,
            "-storepass:env",
            ks_pass_env,
        ],
        timeout=20.0,
    )
    if res.returncode != 0 or getattr(res, "timed_out", False):
        raise PermissionError(f"keytool failed to inspect dedicated lab keystore (exit {res.returncode}).")
    m = KEYTOOL_CERT_SHA256_RE.search(res.stdout)
    if not m:
        raise PermissionError("keytool output did not contain a valid SHA256 certificate fingerprint.")
    hex64 = m.group(1).replace(":", "").lower()
    return normalize_sha256_digest(hex64, label="lab keystore certificate")


def load_trusted_build_manifest(manifest_path: Path) -> dict[str, Any]:
    """Load and structurally validate a Device Lab build manifest JSON."""
    if not manifest_path.is_file() or manifest_path.is_symlink():
        raise FileNotFoundError(f"Trusted lab build manifest does not exist: {manifest_path.name}")
    raw = json.loads(manifest_path.read_text(encoding="utf-8"))
    if not isinstance(raw, dict):
        raise ValueError("Trusted lab build manifest must be a JSON object.")
    pkg = validate_test_package(str(raw.get("test_package", "")))
    apk_sha = normalize_sha256_digest(str(raw.get("apk_sha256", "")), label="build manifest apk_sha256")
    cert_sha = normalize_sha256_digest(
        str(raw.get("signing_cert_sha256", "")), label="build manifest signing_cert_sha256"
    )
    return {
        "test_package": pkg,
        "apk_sha256": apk_sha,
        "signing_cert_sha256": cert_sha,
        "upstream_commit": raw.get("upstream_commit"),
        "rimworld_version": raw.get("rimworld_version"),
        "rimworld_version_full": raw.get("rimworld_version_full"),
        "modprep_rules_version": raw.get("modprep_rules_version"),
        "apk_name": raw.get("apk_name"),
        "keystore_fingerprint_bound": bool(raw.get("keystore_fingerprint_bound", False)),
    }


def verify_apk_before_install(
    apk_path: Path,
    *,
    expected_package_id: str,
    build_manifest_path: Path | None = None,
    expected_apk_sha256: str | None = None,
    trusted_signing_cert_sha256: str | None = None,
    apksigner_binary: Path | None = None,
    aapt2_binary: Path | None = None,
    require_apksigner: bool = True,
    require_aapt2: bool = True,
    runner: CommandRunner | None = None,
) -> dict[str, Any]:
    """Fail-closed verification of APK package ID, artifact digest, and lab signing identity.

    Raises ValueError or PermissionError before any `adb install` can run if:
    - `expected_package_id` is not an isolated CA Device Lab package,
    - `apk_path` is missing, a symlink, or fails ZIP/AXML/SigBlock parsing,
    - neither a trusted `build_manifest_path` nor explicit (`expected_apk_sha256` +
      `trusted_signing_cert_sha256`) provenance is supplied,
    - the APK's actual `AndroidManifest.xml` package ID does not match `expected_package_id`,
    - the APK's SHA-256 digest does not match the trusted artifact digest, or
    - the APK's signer certificate SHA-256 does not match the trusted lab signing certificate.
    """
    safe_pkg = validate_test_package(expected_package_id)
    if not apk_path.exists():
        raise FileNotFoundError("APK file does not exist.")
    if apk_path.is_symlink() or not apk_path.is_file():
        raise PermissionError("Refused symlink or non-regular APK path.")

    trusted_apk_sha: str | None = None
    trusted_cert_sha: str | None = None

    if build_manifest_path is not None:
        manifest = load_trusted_build_manifest(build_manifest_path)
        if manifest["test_package"] != safe_pkg:
            raise PermissionError(
                f"Build manifest package '{manifest['test_package']}' does not match requested '{safe_pkg}'."
            )
        trusted_apk_sha = manifest["apk_sha256"]
        trusted_cert_sha = manifest["signing_cert_sha256"]

    if expected_apk_sha256 is not None:
        norm_expected = normalize_sha256_digest(expected_apk_sha256, label="expected_apk_sha256")
        if trusted_apk_sha is not None and trusted_apk_sha != norm_expected:
            raise PermissionError("Conflicting expected_apk_sha256 vs trusted build manifest digest.")
        trusted_apk_sha = norm_expected

    if trusted_signing_cert_sha256 is not None:
        norm_cert = normalize_sha256_digest(trusted_signing_cert_sha256, label="trusted_signing_cert_sha256")
        if trusted_cert_sha is not None and trusted_cert_sha != norm_cert:
            raise PermissionError("Conflicting trusted_signing_cert_sha256 vs build manifest signing identity.")
        trusted_cert_sha = norm_cert

    if trusted_apk_sha is None:
        raise PermissionError(
            "Refused APK install without trusted artifact SHA-256 provenance "
            "(provide staging build manifest or explicit expected_apk_sha256)."
        )
    if trusted_cert_sha is None:
        raise PermissionError(
            "Refused APK install without trusted lab signing certificate SHA-256 provenance."
        )
    if trusted_cert_sha in UNTRUSTED_CERT_DIGESTS:
        raise PermissionError("Refused placeholder/untrusted signing certificate SHA-256 digest.")

    actual_apk_sha = f"sha256:{sha256_file(apk_path)}"
    if actual_apk_sha != trusted_apk_sha:
        raise PermissionError(
            f"APK artifact SHA-256 mismatch: got {actual_apk_sha}, expected trusted {trusted_apk_sha}."
        )

    actual_manifest_pkg = extract_apk_manifest_package(apk_path)
    # Validate actual manifest package against lab package policy first, then exact match
    validate_test_package(actual_manifest_pkg)
    if actual_manifest_pkg != safe_pkg:
        raise PermissionError(
            f"APK AndroidManifest.xml package mismatch: APK declares '{actual_manifest_pkg}', expected '{safe_pkg}'."
        )

    sig_certs = extract_apk_signing_cert_sha256s(apk_path)
    if len(sig_certs) != 1 or sig_certs[0] != trusted_cert_sha:
        raise PermissionError(
            f"APK signing identity mismatch: APK signer(s) {sig_certs} do not match trusted lab key {trusted_cert_sha}."
        )

    cmd_runner = runner or SubprocessRunner()
    aapt2_verified = False
    if aapt2_binary is not None and aapt2_binary.is_file() and not aapt2_binary.is_symlink():
        aapt_res = cmd_runner.run([str(aapt2_binary), "dump", "badging", str(apk_path)], timeout=20.0)
        if aapt_res.returncode != 0 or getattr(aapt_res, "timed_out", False):
            raise PermissionError(f"aapt2 manifest verification failed (exit {aapt_res.returncode}).")
        m_pkg = AAPT2_BADGING_PKG_RE.search(aapt_res.stdout)
        if not m_pkg or m_pkg.group(1) != safe_pkg:
            raise PermissionError(
                f"aapt2 reported package '{m_pkg.group(1) if m_pkg else None}', expected '{safe_pkg}'."
            )
        aapt2_verified = True
    elif require_aapt2:
        raise PermissionError(
            "Pinned Android SDK aapt2 binary is required for manifest verification before live install or run."
        )

    apksigner_verified = False
    if apksigner_binary is not None and apksigner_binary.is_file() and not apksigner_binary.is_symlink():
        sig_res = cmd_runner.run(
            [str(apksigner_binary), "verify", "--print-certs", str(apk_path)],
            timeout=30.0,
        )
        if sig_res.returncode != 0 or getattr(sig_res, "timed_out", False):
            raise PermissionError(
                f"apksigner cryptographic verification failed (exit {sig_res.returncode}): {sig_res.stderr.strip()}"
            )
        matches = [f"sha256:{m.group(1).lower()}" for m in APKSIGNER_CERT_SHA256_RE.finditer(sig_res.stdout)]
        if not matches or any(d != trusted_cert_sha for d in matches):
            raise PermissionError(
                f"apksigner certificate digest(s) {matches} did not match trusted lab key {trusted_cert_sha}."
            )
        apksigner_verified = True
    elif require_apksigner:
        raise PermissionError(
            "Pinned Android SDK apksigner binary is required for cryptographic APK signature verification."
        )

    return {
        "verified": True,
        "package_id": actual_manifest_pkg,
        "apk_sha256": actual_apk_sha,
        "signing_cert_sha256": sig_certs[0],
        "aapt2_verified": aapt2_verified,
        "apksigner_verified": apksigner_verified,
    }
