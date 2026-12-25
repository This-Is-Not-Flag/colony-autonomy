"""Unit, dry-run, safety-guard, CA-002-R1, and CA-002-R2 regression tests for CA Device Lab (`tools/device_lab/`)."""

from __future__ import annotations

from collections.abc import Callable
import contextlib
import hashlib
import io
import json
import os
from pathlib import Path
import shlex
import socket
import struct
import sys
import tempfile
import threading
import unittest
from unittest import mock
import zipfile

REPO_ROOT = Path(__file__).resolve().parent.parent
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from tools.device_lab.adb import (
    RIMWORLD_DATA_REL,
    SafeAdbClient,
    normalize_and_validate_remote_path,
    parse_adb_devices,
    parse_exit_info,
    parse_gfxinfo_framestats_probe,
    parse_meminfo,
    parse_thermal_and_battery,
    redact_serial,
    validate_adb_serial,
)
from tools.device_lab.agent_rpc import (
    AgentRpcClient,
    AgentSession,
    format_agent_switch_file,
    generate_ephemeral_token,
)
from tools.device_lab.apk_verify import (
    APK_SIG_BLOCK_MAGIC,
    APK_SIG_SCHEME_V2_ID,
    APK_SIG_SCHEME_V3_ID,
    build_java_tool_env,
    extract_apk_manifest_package,
    extract_apk_port_setup_version,
    extract_apk_signing_cert_sha256s,
    extract_keystore_cert_sha256,
    load_trusted_build_manifest,
    resolve_host_jdk_home,
    verify_apk_before_install,
    verify_build_manifest_against_lock,
)
from tools.device_lab.builder import PORT17_BUILD_STEPS, build_port17_test_apk, stage_smoke_test_mod
from tools.device_lab.cli import main as cli_main
from tools.device_lab.command_runner import SubprocessRunner
from tools.device_lab.integrity import (
    NATIVE_ONLY_RIMWORLD_DLLS,
    REQUIRED_RIMWORLD_17_BASE_FILES,
    REQUIRED_RIMWORLD_DATA_MARKER,
    WINDOWING_ASSEMBLY_NAME,
    load_port17_lock,
    read_managed_assembly_metadata,
    sha256_file,
    verify_harmony_assembly,
    verify_port17_checkout,
    verify_rimworld_installation,
)
from tools.device_lab.models import (
    CommandResult,
    DEFAULT_TEST_PACKAGE,
    DeviceProfile,
    ExitInfoResult,
    GfxinfoProbeResult,
    LabPaths,
    MeminfoSnapshot,
    SafetyPolicy,
    ThermalHistory,
    ThermalSnapshot,
    assert_outside_repo,
    validate_physical_device_profile,
    validate_test_package,
)
from tools.device_lab.parsers import (
    aggregate_steady_state_samples,
    parse_applied_graphics_evidence,
    parse_mods_config_xml,
    parse_perf_log_lines,
    parse_perf_timeline_events,
    parse_scene_set_events,
    parse_smoke_mod_markers,
    parse_startup_ms,
    parse_trusted_animal_count,
)
from tools.device_lab.redactor import (
    build_baseline_benchmark_report,
    hash_bundle_directory,
    redact_text,
)
from tools.device_lab.runner import (
    OwnedDeviceMutationScope,
    build_isolated_mods_config_xml,
    check_thermal_guard,
    cleanup_temporary_device_state,
    execute_cleanup_plan,
    format_mobile_settings_config,
    format_perftest_config,
    redact_private_bundle_to_public_report,
    run_benchmark_workflow,
    run_smoke_workflow,
    validate_lab_save_name,
)

VALID_MINIMAL_RWS_XML = (
    '<?xml version="1.0" encoding="utf-8"?>\n'
    "<savegame><meta><gameVersion>1.7.5028 rev893</gameVersion></meta></savegame>\n"
)


def _build_minimal_pe_dll_bytes(extra_ascii: bytes = b"") -> bytes:
    """Build a minimal non-executable native PE (`MZ` + `PE\\0\\0`) stub without an ECMA-335 CLI header."""
    pe_offset = 0x40
    header = b"MZ" + (b"\x00" * (0x3C - 2)) + struct.pack("<I", pe_offset)
    body = b"PE\x00\x00" + (b"\x00" * 64) + extra_ascii
    if len(header) + len(body) < 160:
        body += b"\x00" * (160 - len(header) - len(body))
    return header + body


def _encode_ecma335_compressed_uint(val: int) -> bytes:
    if val < 0x80:
        return bytes([val])
    if val < 0x4000:
        return bytes([0x80 | (val >> 8), val & 0xFF])
    return bytes([0xC0 | (val >> 24), (val >> 16) & 0xFF, (val >> 8) & 0xFF, val & 0xFF])


def _build_minimal_ecma335_assembly_bytes(
    assembly_name: str,
    *,
    version: tuple[int, int, int, int] = (1, 0, 0, 0),
    defined_types: tuple[tuple[str, str], ...] = (),
    file_version: str | None = None,
    informational_version: str | None = None,
    trailing_bytes: bytes = b"",
) -> bytes:
    """Build a valid non-executable PE32 ECMA-335 CLI assembly (`BSJB`, `#~`, `#Strings`, `#GUID`, `#Blob`)."""
    strings_buf = bytearray(b"\x00")
    str_offsets: dict[str, int] = {"": 0}

    def _add_str(text: str) -> int:
        if not text:
            return 0
        if text in str_offsets:
            return str_offsets[text]
        off = len(strings_buf)
        strings_buf.extend(text.encode("utf-8") + b"\x00")
        str_offsets[text] = off
        return off

    blob_buf = bytearray(b"\x00")

    def _add_blob(payload: bytes) -> int:
        if not payload:
            return 0
        off = len(blob_buf)
        blob_buf.extend(_encode_ecma335_compressed_uint(len(payload)) + payload)
        return off

    mod_name_idx = _add_str(f"{assembly_name}.dll")
    lt_mod_idx = _add_str("<Module>")
    asm_name_idx = _add_str(assembly_name)

    attr_specs: list[tuple[str, str]] = []
    if file_version is not None:
        attr_specs.append(("AssemblyFileVersionAttribute", file_version))
    if informational_version is not None:
        attr_specs.append(("AssemblyInformationalVersionAttribute", informational_version))

    typeref_rows: list[bytes] = []
    memberref_rows: list[bytes] = []
    customattr_rows: list[bytes] = []
    if attr_specs:
        ns_idx = _add_str("System.Reflection")
        ctor_idx = _add_str(".ctor")
        ctor_sig_idx = _add_blob(b"\x20\x01\x01\x0e")
        for r_idx, (attr_type_name, attr_val) in enumerate(attr_specs, start=1):
            tn_idx = _add_str(attr_type_name)
            typeref_rows.append(struct.pack("<HHH", 0, tn_idx, ns_idx))
            memberref_rows.append(struct.pack("<HHH", (r_idx << 3) | 1, ctor_idx, ctor_sig_idx))
            v_utf8 = attr_val.encode("utf-8")
            ca_blob = struct.pack("<H", 0x0001) + _encode_ecma335_compressed_uint(len(v_utf8)) + v_utf8 + b"\x00\x00"
            val_blob_idx = _add_blob(ca_blob)
            # Parent = Assembly row 1 -> (1 << 5) | 14 == 46; Type = MemberRef row r_idx -> (r_idx << 3) | 3
            customattr_rows.append(struct.pack("<HHH", (1 << 5) | 14, (r_idx << 3) | 3, val_blob_idx))

    typedef_rows: list[bytes] = [struct.pack("<IHHHHH", 0, lt_mod_idx, 0, 0, 1, 1)]
    for ns_val, nm_val in defined_types:
        typedef_rows.append(
            struct.pack("<IHHHHH", 0x00100001, _add_str(nm_val), _add_str(ns_val), 0, 1, 1)
        )

    module_row = struct.pack("<HHHHH", 0, mod_name_idx, 1, 0, 0)
    maj, min_v, bld, rev = version
    assembly_row = struct.pack("<IHHHHIHHH", 0x8004, maj, min_v, bld, rev, 0, 0, asm_name_idx, 0)

    while len(strings_buf) % 4 != 0:
        strings_buf.append(0)
    while len(blob_buf) % 4 != 0:
        blob_buf.append(0)
    guid_bytes = b"\x00" * 16

    populated_tables: list[tuple[int, int, bytes]] = [(0x00, 1, module_row)]
    if typeref_rows:
        populated_tables.append((0x01, len(typeref_rows), b"".join(typeref_rows)))
    populated_tables.append((0x02, len(typedef_rows), b"".join(typedef_rows)))
    if memberref_rows:
        populated_tables.append((0x0A, len(memberref_rows), b"".join(memberref_rows)))
    if customattr_rows:
        populated_tables.append((0x0C, len(customattr_rows), b"".join(customattr_rows)))
    populated_tables.append((0x20, 1, assembly_row))

    valid_mask = 0
    for tid, _cnt, _payload in populated_tables:
        valid_mask |= 1 << tid

    t_stream = bytearray(struct.pack("<IBBBBQQ", 0, 2, 0, 0, 1, valid_mask, 0))
    for _tid, cnt, _payload in populated_tables:
        t_stream.extend(struct.pack("<I", cnt))
    for _tid, _cnt, payload in populated_tables:
        t_stream.extend(payload)
    while len(t_stream) % 4 != 0:
        t_stream.append(0)

    ver_str = b"v4.0.30319\x00\x00"  # 12 bytes
    # 16 (BSJB root) + 12 (ver_str) + 4 (flags/streams) + (12 + 20 + 16 + 16 stream headers) == 96 bytes
    off_tilde = 96
    off_strings = off_tilde + len(t_stream)
    off_guid = off_strings + len(strings_buf)
    off_blob = off_guid + len(guid_bytes)

    meta_root = (
        struct.pack("<IHHII", 0x424A5342, 1, 1, 0, len(ver_str))
        + ver_str
        + struct.pack("<HH", 0, 4)
        + struct.pack("<II", off_tilde, len(t_stream))
        + b"#~\x00\x00"
        + struct.pack("<II", off_strings, len(strings_buf))
        + b"#Strings\x00\x00\x00\x00"
        + struct.pack("<II", off_guid, len(guid_bytes))
        + b"#GUID\x00\x00\x00"
        + struct.pack("<II", off_blob, len(blob_buf))
        + b"#Blob\x00\x00\x00"
        + bytes(t_stream)
        + bytes(strings_buf)
        + guid_bytes
        + bytes(blob_buf)
    )

    cor20_header = struct.pack("<IHHIII", 72, 2, 5, 0x2000 + 72, len(meta_root), 1) + (b"\x00" * 52)
    sec_payload = cor20_header + meta_root + trailing_bytes
    raw_sec_size = ((len(sec_payload) + 0x1FF) // 0x200) * 0x200
    padded_sec = sec_payload + (b"\x00" * (raw_sec_size - len(sec_payload)))

    dos_hdr = b"MZ" + (b"\x00" * (0x3C - 2)) + struct.pack("<I", 0x80) + (b"\x00" * (0x80 - 0x40))
    coff_hdr = b"PE\x00\x00" + struct.pack("<HHIIIHH", 0x014C, 1, 0, 0, 0, 0xE0, 0x2002)
    opt_hdr = bytearray(0xE0)
    struct.pack_into("<H", opt_hdr, 0, 0x010B)
    struct.pack_into("<I", opt_hdr, 92, 16)
    struct.pack_into("<II", opt_hdr, 96 + 14 * 8, 0x2000, 72)

    sec_hdr = struct.pack(
        "<8sIIIIIIHHI",
        b".text\x00\x00\x00",
        len(sec_payload),
        0x2000,
        raw_sec_size,
        0x200,
        0,
        0,
        0,
        0,
        0x60000020,
    )
    headers = dos_hdr + coff_hdr + bytes(opt_hdr) + sec_hdr
    padded_headers = headers + (b"\x00" * (0x200 - len(headers)))
    return padded_headers + padded_sec


def _write_valid_harmony_304_dll(
    path: Path,
    *,
    version_text: str = "3.0.4",
    package_id: str = "brrainz.harmony",
) -> Path:
    """Create an official `brrainz.harmony` Workshop 2009463077 mod layout with real ECMA-335 CLI assemblies."""
    # Place inside `<mod_root>/1.7/Assemblies/0Harmony.dll` so official source layout checks succeed
    if path.parent.name.lower() == "assemblies" and path.parent.parent.name == "1.7":
        mod_root = path.parent.parent.parent
        dll_target = path
    else:
        mod_root = path.parent / f"{path.stem}_workshop_2009463077"
        dll_target = mod_root / "1.7" / "Assemblies" / "0Harmony.dll"

    (mod_root / "About").mkdir(parents=True, exist_ok=True)
    (mod_root / "About" / "About.xml").write_text(
        f"<ModMetaData><name>Harmony</name><packageId>{package_id}</packageId></ModMetaData>\n",
        encoding="utf-8",
    )
    asm_dir = dll_target.parent
    asm_dir.mkdir(parents=True, exist_ok=True)

    v_parts = [int(p) if p.isdigit() else 0 for p in version_text.split(".")]
    while len(v_parts) < 4:
        v_parts.append(0)
    mod_ver_tuple = (v_parts[0], v_parts[1], v_parts[2], v_parts[3])
    harmony_core_ver = (v_parts[0], 0, 0, 0) if version_text == "3.0.4" else mod_ver_tuple
    harmony_info_ver = "3.0.0-rc.7" if version_text == "3.0.4" else version_text

    dll_target.write_bytes(
        _build_minimal_ecma335_assembly_bytes(
            "0Harmony",
            version=harmony_core_ver,
            defined_types=(("HarmonyLib", "Harmony"),),
            file_version=f"{harmony_core_ver[0]}.{harmony_core_ver[1]}.{harmony_core_ver[2]}.{harmony_core_ver[3]}",
            informational_version=harmony_info_ver,
        )
    )
    (asm_dir / "HarmonyMod.dll").write_bytes(
        _build_minimal_ecma335_assembly_bytes(
            "HarmonyMod",
            version=mod_ver_tuple,
            defined_types=(("HarmonyMod", "HarmonyMain"),),
            file_version=f"{mod_ver_tuple[0]}.{mod_ver_tuple[1]}.{mod_ver_tuple[2]}.{mod_ver_tuple[3]}",
            informational_version=version_text,
        )
    )
    (asm_dir / "HarmonyMod.RuntimeIL.dll").write_bytes(
        _build_minimal_ecma335_assembly_bytes(
            "HarmonyMod.RuntimeIL",
            version=mod_ver_tuple,
            defined_types=(("HarmonyMod", "RuntimeIL"),),
        )
    )
    return dll_target


def _populate_valid_rimworld_5028_dir(
    rw_dir: Path,
    *,
    version_line: str = "1.7.5028 rev893\n",
) -> Path:
    """Populate a synthetic directory matching all 18 Port17 v2026.12.05 build-input file contracts."""
    rw_dir.mkdir(parents=True, exist_ok=True)
    for rel_name in (*REQUIRED_RIMWORLD_17_BASE_FILES, WINDOWING_ASSEMBLY_NAME):
        target = rw_dir / rel_name
        if rel_name == "Version.txt":
            target.write_text(version_line, encoding="utf-8")
        elif rel_name == "RimWorld.runtimeconfig.json":
            target.write_text('{"runtimeOptions":{"tfm":"net10.0"}}\n', encoding="utf-8")
        elif rel_name == "RimWorld.deps.json":
            target.write_text('{"targets":{}}\n', encoding="utf-8")
        elif rel_name == "Assets.zip":
            zbuf = io.BytesIO()
            with zipfile.ZipFile(zbuf, "w", compression=zipfile.ZIP_STORED) as zf:
                zf.writestr("placeholder.txt", "clean-room-test")
            target.write_bytes(zbuf.getvalue())
        elif rel_name.endswith(".dll"):
            if rel_name in NATIVE_ONLY_RIMWORLD_DLLS:
                target.write_bytes(_build_minimal_pe_dll_bytes(rel_name.encode("ascii")))
            else:
                target.write_bytes(_build_minimal_ecma335_assembly_bytes(Path(rel_name).stem))
    about_xml = rw_dir / REQUIRED_RIMWORLD_DATA_MARKER
    about_xml.parent.mkdir(parents=True, exist_ok=True)
    about_xml.write_text(
        "<ModMetaData><name>Core</name><packageId>ludeon.rimworld</packageId></ModMetaData>\n",
        encoding="utf-8",
    )
    return rw_dir


def _encode_minimal_axml_manifest(package_name: str) -> bytes:
    """Build a minimal valid compiled Android binary XML (`RES_XML_TYPE = 0x0003`) with `manifest/@package`."""
    strings = ["manifest", "package", package_name]
    encoded_entries: list[bytes] = []
    offsets: list[int] = []
    cur = 0
    for s in strings:
        raw = s.encode("utf-8")
        if len(s) >= 128 or len(raw) >= 128:
            raise ValueError("Test helper expects short package strings (<128 bytes).")
        entry = bytes([len(s), len(raw)]) + raw + b"\x00"
        offsets.append(cur)
        encoded_entries.append(entry)
        cur += len(entry)

    pool_data = b"".join(encoded_entries)
    while len(pool_data) % 4 != 0:
        pool_data += b"\x00"

    sp_header_size = 28
    strings_start = sp_header_size + len(strings) * 4
    sp_chunk_size = strings_start + len(pool_data)
    sp_chunk = (
        struct.pack(
            "<HHIIIIII",
            0x0001,  # RES_STRING_POOL_TYPE
            sp_header_size,
            sp_chunk_size,
            len(strings),
            0,
            0x0100,  # UTF8_FLAG
            strings_start,
            0,
        )
        + b"".join(struct.pack("<I", off) for off in offsets)
        + pool_data
    )

    elem_header_size = 16
    elem_chunk_size = 16 + 20 + 20
    no_entry = 0xFFFFFFFF
    elem_node = struct.pack("<HHIII", 0x0102, elem_header_size, elem_chunk_size, 1, no_entry)
    elem_ext = struct.pack(
        "<IIHHHHHH",
        no_entry,
        0,  # "manifest"
        20,
        20,
        1,
        0,
        0,
        0,
    )
    attr_pkg = struct.pack(
        "<IIIHBBI",
        no_entry,
        1,  # "package"
        2,  # package_name
        8,
        0,
        0x03,  # TYPE_STRING
        2,
    )
    elem_chunk = elem_node + elem_ext + attr_pkg

    xml_header_size = 8
    xml_total_size = xml_header_size + len(sp_chunk) + len(elem_chunk)
    xml_header = struct.pack("<HHI", 0x0003, xml_header_size, xml_total_size)
    return xml_header + sp_chunk + elem_chunk


def _len_prefixed(payload: bytes) -> bytes:
    return struct.pack("<I", len(payload)) + payload


def _build_v2_or_v3_scheme_value(cert_der: bytes) -> bytes:
    certificates = _len_prefixed(cert_der)
    digests = b""
    signed_data = _len_prefixed(digests) + _len_prefixed(certificates) + _len_prefixed(b"")
    signer = _len_prefixed(signed_data) + _len_prefixed(b"") + _len_prefixed(b"test-pubkey")
    signers = _len_prefixed(signer)
    return _len_prefixed(signers)


def _build_synthetic_apk_bytes(
    package_name: str,
    *,
    signed_v2_cert_seed: bytes | None = b"ca-device-lab-unit-test-signing-cert-v1",
    signed_v3_cert_seed: bytes | None = None,
    port_setup_rules_hash: str | None = "0123456789abcdef",
    port_setup_target_build: str = "1.7.5028",
) -> tuple[bytes, str | None]:
    """Create an in-memory ZIP APK with binary AXML `AndroidManifest.xml`, `assets/version.txt`, and optional v2/v3 SigBlock."""
    axml = _encode_minimal_axml_manifest(package_name)
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w", compression=zipfile.ZIP_STORED) as zf:
        zf.writestr("AndroidManifest.xml", axml)
        zf.writestr("classes.dex", b"dex\n035\x00" + b"\x00" * 32)
        if port_setup_rules_hash is not None:
            zf.writestr("assets/version.txt", f"{port_setup_rules_hash}\n{port_setup_target_build}\n")
    raw_zip = buf.getvalue()

    if signed_v2_cert_seed is None and signed_v3_cert_seed is None:
        return raw_zip, None

    eocd_pos = raw_zip.rfind(b"PK\x05\x06")
    assert eocd_pos != -1
    (_disk, _cd_disk, entries_disk, entries_total, cd_size, cd_offset) = struct.unpack_from(
        "<HHHHII", raw_zip, eocd_pos + 4
    )

    pairs: list[bytes] = []
    primary_cert_sha: str | None = None

    def _make_der(seed: bytes) -> bytes:
        body = hashlib.sha512(seed).digest()
        return bytes([0x30, len(body)]) + body

    if signed_v2_cert_seed is not None:
        v2_der = _make_der(signed_v2_cert_seed)
        primary_cert_sha = f"sha256:{hashlib.sha256(v2_der).hexdigest()}"
        v2_val = _build_v2_or_v3_scheme_value(v2_der)
        pair_payload = struct.pack("<I", APK_SIG_SCHEME_V2_ID) + v2_val
        pairs.append(struct.pack("<Q", len(pair_payload)) + pair_payload)

    if signed_v3_cert_seed is not None:
        v3_der = _make_der(signed_v3_cert_seed)
        primary_cert_sha = f"sha256:{hashlib.sha256(v3_der).hexdigest()}"
        v3_val = _build_v2_or_v3_scheme_value(v3_der)
        pair_payload = struct.pack("<I", APK_SIG_SCHEME_V3_ID) + v3_val
        pairs.append(struct.pack("<Q", len(pair_payload)) + pair_payload)

    pairs_blob = b"".join(pairs)
    block_size_excluding_header = len(pairs_blob) + 8 + 16
    sig_block = (
        struct.pack("<Q", block_size_excluding_header)
        + pairs_blob
        + struct.pack("<Q", block_size_excluding_header)
        + APK_SIG_BLOCK_MAGIC
    )

    new_cd_offset = cd_offset + len(sig_block)
    new_eocd = (
        raw_zip[eocd_pos : eocd_pos + 4]
        + struct.pack("<HHHHII", 0, 0, entries_disk, entries_total, cd_size, new_cd_offset)
        + raw_zip[eocd_pos + 20 :]
    )
    signed_apk = raw_zip[:cd_offset] + sig_block + raw_zip[cd_offset:eocd_pos] + new_eocd
    return signed_apk, primary_cert_sha


def _format_keytool_sha256(cert_sha256: str) -> str:
    raw_hex = cert_sha256.split(":", 1)[-1].upper()
    colon_pairs = ":".join(raw_hex[i : i + 2] for i in range(0, 64, 2))
    return f"Certificate fingerprints:\n\t SHA256: {colon_pairs}\n"


def _stage_verified_lab_apk_and_sdk_tools(
    lab_paths: LabPaths,
    *,
    package_name: str = DEFAULT_TEST_PACKAGE,
    cert_seed: bytes = b"ca-device-lab-keystore-cert-v1",
    port_setup_rules_hash: str = "0123456789abcdef",
) -> dict[str, object]:
    """Create stub pinned SDK/JDK binaries and a verified lock-bound lab APK + build manifest inside `lab_paths`."""
    lab_paths.ensure_dirs()
    bt_dir = lab_paths.deps_dir / "android-sdk" / "build-tools" / "34.0.0"
    jdk_bin = lab_paths.deps_dir / "jdk-11.0.14.1+1" / "bin"
    bt_dir.mkdir(parents=True, exist_ok=True)
    jdk_bin.mkdir(parents=True, exist_ok=True)
    (lab_paths.deps_dir / ".fetched").mkdir(parents=True, exist_ok=True)

    for tool_path in (
        bt_dir / "apksigner",
        bt_dir / "apksigner.bat",
        bt_dir / "aapt2",
        bt_dir / "aapt2.exe",
        jdk_bin / "java",
        jdk_bin / "java.exe",
        jdk_bin / "keytool",
        jdk_bin / "keytool.exe",
    ):
        tool_path.write_text("stub-binary\n", encoding="utf-8")

    apk_bytes, cert_sha = _build_synthetic_apk_bytes(
        package_name,
        signed_v2_cert_seed=cert_seed,
        port_setup_rules_hash=port_setup_rules_hash,
    )
    assert cert_sha is not None
    apk_path = lab_paths.staged_apk_path(package_name)
    apk_path.write_bytes(apk_bytes)
    apk_sha = f"sha256:{sha256_file(apk_path)}"
    lock = load_port17_lock(REPO_ROOT)
    manifest_path = lab_paths.build_manifest_path(package_name)
    manifest_path.write_text(
        json.dumps(
            {
                "manifest_schema_version": "1.1.0",
                "official_evidence_eligible": True,
                "upstream_commit": lock["pinned_commit_sha"],
                "upstream_tree": lock["pinned_tree_sha"],
                "upstream_dirty": False,
                "dotnet_runtime_version": lock["runtime_target"]["dotnet_version"],
                "modprep_rules_version": lock["runtime_target"]["modprep_rules_version"],
                "test_package": package_name,
                "apk_sha256": apk_sha,
                "signing_cert_sha256": cert_sha,
                "port_setup_rules_hash": port_setup_rules_hash,
                "port_setup_target_build": "1.7.5028",
                "rimworld_version": "1.7.5028",
                "rimworld_version_full": "1.7.5028 rev893",
                "harmony_version": "3.0.4",
                "lawful_provenance_attested": True,
                "keystore_fingerprint_bound": True,
                "apksigner_verified": True,
                "aapt2_verified": True,
            },
            indent=2,
        )
        + "\n",
        encoding="utf-8",
    )
    raw_hex = cert_sha.split(":", 1)[1]
    return {
        "apk_path": apk_path,
        "apk_bytes": apk_bytes,
        "apk_sha256": apk_sha,
        "cert_sha256": cert_sha,
        "manifest_path": manifest_path,
        "apksigner_path": bt_dir / ("apksigner.bat" if os.name == "nt" else "apksigner"),
        "aapt2_path": bt_dir / ("aapt2.exe" if os.name == "nt" else "aapt2"),
        "keytool_path": jdk_bin / ("keytool.exe" if os.name == "nt" else "keytool"),
        "apksigner_stdout": f"Signer #1 certificate SHA-256 digest: {raw_hex}\n",
        "aapt2_stdout": f"package: name='{package_name}' versionCode='1' versionName='1.0'\n",
        "keytool_stdout": _format_keytool_sha256(cert_sha),
    }


def _canonicalize_remote(path_str: str) -> str:
    unquoted = path_str.strip().strip("'")
    if unquoted.startswith("/sdcard/"):
        return "/storage/emulated/0/" + unquoted[len("/sdcard/") :]
    return unquoted


def _default_imported_remote_fs(
    package_id: str = DEFAULT_TEST_PACKAGE,
    *,
    rimworld_version_full: str = "1.7.5028 rev893",
    setup_result: str = "ok",
) -> dict[str, bytes]:
    """Build an in-memory remote filesystem representing a completed on-device `PortSetup` import."""
    base = f"/storage/emulated/0/Android/data/{package_id}/files"
    return {
        f"{base}/setup/result.txt": f"{setup_result}\n".encode("utf-8"),
        f"{base}/game/port-setup.txt": f"0123456789abcdef\n{rimworld_version_full}\n".encode("utf-8"),
        f"{base}/game/Version.txt": f"{rimworld_version_full}\n".encode("utf-8"),
        f"{base}/game/Assembly-CSharp.dll": _build_minimal_pe_dll_bytes(b"Assembly-CSharp"),
        f"{base}/game/Assets.zip": b"PK\x03\x04stub-assets",
        f"{base}/game/Data/Core/About/About.xml": b"<ModMetaData><packageId>ludeon.rimworld</packageId></ModMetaData>\n",
        f"{base}/logs/stderr.txt": b"",
        f"{base}/{RIMWORLD_DATA_REL}/Config/Prefs.xml": (
            b"<PrefsData><uiScale>1.0</uiScale><plantWindSway>true</plantWindSway></PrefsData>\n"
        ),
    }


class FakeCommandRunner:
    """Deterministic stub CommandRunner simulating remote `/system/bin/sh` quoting, APK tools, and virtual remote FS."""

    def __init__(
        self,
        responses: dict[str, CommandResult] | None = None,
        handler: Callable[[list[str]], CommandResult | None] | None = None,
        *,
        remote_fs: dict[str, bytes] | None = None,
        installed_apk_bytes: bytes | None = None,
        installed_package_id: str = DEFAULT_TEST_PACKAGE,
        installed_cert_sha256: str | None = None,
    ) -> None:
        self.responses = responses or {}
        self.handler = handler
        self.remote_fs: dict[str, bytes] = (
            dict(remote_fs) if remote_fs is not None else _default_imported_remote_fs(installed_package_id)
        )
        self.installed_apk_bytes = installed_apk_bytes
        self.installed_package_id = installed_package_id
        self.installed_cert_sha256 = installed_cert_sha256
        self.calls: list[list[str]] = []

    def run(self, cmd, *, timeout=30.0, cwd=None, env=None) -> CommandResult:
        cmd_list = [str(c) for c in cmd]
        self.calls.append(cmd_list)
        if self.handler is not None:
            handled = self.handler(cmd_list)
            if handled is not None:
                return handled
        joined = " ".join(cmd_list)
        for key, result in self.responses.items():
            if key in joined:
                return result

        # Simulate `apksigner verify --print-certs` and `aapt2 dump badging` when installed_apk_bytes/cert configured
        if "verify" in cmd_list and "--print-certs" in cmd_list and self.installed_cert_sha256 is not None:
            raw_hex = self.installed_cert_sha256.split(":", 1)[-1]
            return CommandResult(
                cmd_list,
                0,
                f"Signer #1 certificate SHA-256 digest: {raw_hex}\n",
                "",
                0.01,
            )
        if "dump" in cmd_list and "badging" in cmd_list and self.installed_apk_bytes is not None:
            return CommandResult(
                cmd_list,
                0,
                f"package: name='{self.installed_package_id}' versionCode='1'\n",
                "",
                0.01,
            )

        # Simulate `adb [-s <SER>] ...` subcommands against `self.remote_fs`
        if "shell" in cmd_list:
            sh_idx = cmd_list.index("shell")
            remote_tokens_raw = cmd_list[sh_idx + 1 :]
            remote_cmd_str = " ".join(remote_tokens_raw)

            # Realistic Android `/system/bin/sh -c` tokenization for `date`
            if remote_tokens_raw and remote_tokens_raw[0] == "date":
                parsed_remote = shlex.split(remote_cmd_str)
                if len(parsed_remote) != 2 or not parsed_remote[1].startswith("+"):
                    return CommandResult(
                        cmd_list,
                        1,
                        "",
                        f"date: unexpected operands in remote sh: {parsed_remote!r}\n",
                        0.01,
                    )
                return CommandResult(cmd_list, 0, "2026-12-24 12:00:00.000\n", "", 0.01)

            if remote_tokens_raw[:2] == ["test", "-L"]:
                return CommandResult(cmd_list, 1, "", "", 0.01)

            if remote_tokens_raw[:2] == ["realpath", "-m"] and len(remote_tokens_raw) >= 3:
                canonical = _canonicalize_remote(remote_tokens_raw[2])
                return CommandResult(cmd_list, 0, f"{canonical}\n", "", 0.01)

            if remote_tokens_raw[:2] == ["pm", "path"] and len(remote_tokens_raw) >= 3:
                if self.installed_apk_bytes is not None and remote_tokens_raw[2] == self.installed_package_id:
                    return CommandResult(
                        cmd_list,
                        0,
                        f"package:/data/app/~~{self.installed_package_id}~~/base.apk\n",
                        "",
                        0.01,
                    )
                return CommandResult(cmd_list, 1, "", "", 0.01)

            if "CA_STATE:FILE" in remote_cmd_str:
                # Extract single-quoted path from probe script
                parts = shlex.split(remote_cmd_str)
                target_paths = [p for p in parts if p.startswith("/storage/") or p.startswith("/sdcard/")]
                if target_paths:
                    canon = _canonicalize_remote(target_paths[0])
                    if canon in self.remote_fs:
                        return CommandResult(cmd_list, 0, "CA_STATE:FILE\n", "", 0.01)
                    if any(k.startswith(canon.rstrip("/") + "/") for k in self.remote_fs):
                        return CommandResult(cmd_list, 0, "CA_STATE:DIR\n", "", 0.01)
                    return CommandResult(cmd_list, 0, "CA_STATE:ABSENT\n", "", 0.01)

            if "CA_NONEMPTY:YES" in remote_cmd_str:
                parts = shlex.split(remote_cmd_str)
                target_paths = [p for p in parts if p.startswith("/storage/") or p.startswith("/sdcard/")]
                if target_paths:
                    canon = _canonicalize_remote(target_paths[0])
                    nonempty = canon in self.remote_fs and len(self.remote_fs[canon]) > 0
                    return CommandResult(
                        cmd_list, 0, "CA_NONEMPTY:YES\n" if nonempty else "CA_NONEMPTY:NO\n", "", 0.01
                    )

            if remote_tokens_raw[:3] == ["rm", "-f", "--"] and len(remote_tokens_raw) >= 4:
                canon = _canonicalize_remote(remote_tokens_raw[3])
                self.remote_fs.pop(canon, None)
                return CommandResult(cmd_list, 0, "", "", 0.01)

            if remote_tokens_raw[:1] == ["rmdir"] and len(remote_tokens_raw) >= 2:
                return CommandResult(cmd_list, 0, "", "", 0.01)

        if "push" in cmd_list:
            p_idx = cmd_list.index("push")
            if p_idx + 2 < len(cmd_list):
                local_src = Path(cmd_list[p_idx + 1])
                remote_dst = _canonicalize_remote(cmd_list[p_idx + 2])
                if local_src.is_file():
                    self.remote_fs[remote_dst] = local_src.read_bytes()
                return CommandResult(cmd_list, 0, "1 file pushed\n", "", 0.01)

        if "pull" in cmd_list:
            p_idx = cmd_list.index("pull")
            if p_idx + 2 < len(cmd_list):
                remote_src_raw = cmd_list[p_idx + 1]
                local_dst = Path(cmd_list[p_idx + 2])
                if remote_src_raw.startswith("/data/app/") and self.installed_apk_bytes is not None:
                    local_dst.parent.mkdir(parents=True, exist_ok=True)
                    local_dst.write_bytes(self.installed_apk_bytes)
                    return CommandResult(cmd_list, 0, "1 file pulled\n", "", 0.01)
                canon = _canonicalize_remote(remote_src_raw)
                if canon in self.remote_fs:
                    local_dst.parent.mkdir(parents=True, exist_ok=True)
                    local_dst.write_bytes(self.remote_fs[canon])
                    return CommandResult(cmd_list, 0, "1 file pulled\n", "", 0.01)
                return CommandResult(cmd_list, 1, "", "remote object does not exist", 0.01)

        if "install" in cmd_list and "-r" in cmd_list:
            apk_arg = Path(cmd_list[-1])
            if apk_arg.is_file():
                self.installed_apk_bytes = apk_arg.read_bytes()
            return CommandResult(cmd_list, 0, "Success\n", "", 0.05)

        return CommandResult(command=cmd_list, returncode=0, stdout="", stderr="", duration_s=0.01)


def _physical_device_adb_responses(
    serial: str = "PHYS_ARM64_01",
    *,
    ca_commit: str = "89f768be7e9a68e360fa066245ff0734d3d0fcfb",
) -> dict[str, CommandResult]:
    """Standard read-only ADB & Git property responses for a verified physical ARM64 Android device."""
    return {
        "devices -l": CommandResult([], 0, f"List of devices attached\n{serial} device model:Pixel_Test\n", "", 0.01),
        "getprop ro.product.model": CommandResult([], 0, "Pixel-Test-ARM64\n", "", 0.01),
        "getprop ro.product.manufacturer": CommandResult([], 0, "TestOEM\n", "", 0.01),
        "getprop ro.hardware": CommandResult([], 0, "qcom\n", "", 0.01),
        "getprop ro.soc.model": CommandResult([], 0, "SM8650\n", "", 0.01),
        "getprop ro.product.cpu.abi": CommandResult([], 0, "arm64-v8a\n", "", 0.01),
        "getprop ro.product.cpu.abilist": CommandResult([], 0, "arm64-v8a,armeabi-v7a\n", "", 0.01),
        "getprop ro.build.version.release": CommandResult([], 0, "14\n", "", 0.01),
        "getprop ro.build.version.sdk": CommandResult([], 0, "34\n", "", 0.01),
        "getprop ro.kernel.qemu": CommandResult([], 0, "0\n", "", 0.01),
        "getprop ro.build.characteristics": CommandResult([], 0, "nosdcard\n", "", 0.01),
        "cat /proc/meminfo": CommandResult([], 0, "MemTotal:       12582912 kB\n", "", 0.01),
        "df -k /sdcard": CommandResult(
            [], 0, "Filesystem 1K-blocks Used Available Use%\n/dev/fuse 100000000 20000000 80000000 20%\n", "", 0.01
        ),
        "dumpsys SurfaceFlinger": CommandResult(
            [], 0, "GLES: Qualcomm, Adreno (TM) 750, OpenGL ES 3.2 V@0744.0\n", "", 0.01
        ),
        "pm list features": CommandResult([], 0, "feature:android.hardware.vulkan.version=4206592\n", "", 0.01),
        "shell wm size": CommandResult([], 0, "Physical size: 1080x2400\n", "", 0.01),
        "rev-parse HEAD": CommandResult([], 0, f"{ca_commit}\n", "", 0.01),
        "status --porcelain": CommandResult([], 0, "", "", 0.01),
    }


def _render_stock_benchmark_log(
    pid: int,
    *,
    save_name: str = "ca_lab_baseline_10p",
    colonists: int = 10,
    all_pawns: int = 10,
    include_graphics_logs: bool = True,
    trusted_animal_count: int | None = None,
    elapsed_points: tuple[float, ...] = (15.0, 35.0, 40.0, 45.0, 210.0),
) -> str:
    """Render realistic PID-scoped Port17 benchmark logcat lines (plus a contaminating PID 999 line)."""
    lines = [
        "12-24 12:00:05.100   999  1001 I port17  : [mobile] perf: 12.0 fps, 45 tps (Normal), frame median 83.0 ms, 99% 120.0, longest 180; main 99% on cpu7 at 1800/3200, render 50% on cpu6 at 1800/2800, process 210%; gc 9/2/1 pause 45 ms, alloc 40.0 MB/s, gen0 at last gc 30.00 MB, promoted 8.00 MB; frames=30 schedule=2 wait 0.0ms batches 8; scene 1 for 40.0 s",
        f"12-24 12:00:10.100  {pid}  4215 I port17  : [mobile] perf: measuring every 5 s, loading '{save_name}', speed 3, camera 24",
    ]
    if include_graphics_logs:
        lines.extend(
            [
                f"12-24 12:00:11.000  {pid}  4215 I port17  : [mobile] resolution: the screen's own, 1080p and 720p offered",
                f"12-24 12:00:11.200  {pid}  4215 I port17  : [port17] astc: off, textures stay RGBA",
            ]
        )
    lines.extend(
        [
            f"12-24 12:00:14.800  {pid}  4215 I port17  : [mobile] main menu 14.8 s after the runtime started",
            f"12-24 12:00:18.000  {pid}  4215 I port17  : [mobile] perf: loading the saved game {save_name}",
            f"12-24 12:00:22.100  {pid}  4215 I port17  : [mobile] perf: scene set (map 250x250, {all_pawns} pawns spawned, {colonists} colonists, speed Superfast)",
        ]
    )
    if trusted_animal_count is not None:
        lines.append(
            f"12-24 12:00:22.200  {pid}  4215 I port17  : "
            f"[CA-Telemetry] map_pawns all={all_pawns} colonists={colonists} animals={trusted_animal_count}"
        )
    sample_specs = [
        (58.2, 345, 16.8, 21.4, 28),
        (59.4, 358, 16.6, 19.2, 24),
        (59.8, 360, 16.5, 18.8, 22),
        (59.6, 359, 16.7, 19.5, 25),
        (41.0, 210, 24.4, 40.0, 65),
    ]
    for idx, elapsed in enumerate(elapsed_points):
        fps, tps, p50, p99, longest = sample_specs[min(idx, len(sample_specs) - 1)]
        lines.append(
            f"12-24 12:01:{idx:02d}.100  {pid}  4215 I port17  : "
            f"[mobile] perf: {fps:.1f} fps, {tps} tps (Superfast), frame median {p50:.1f} ms, 99% {p99:.1f}, longest {longest}; "
            f"main 84% on cpu7 at 2900/3200, render 32% on cpu6 at 2400/2800, process 162%; "
            f"gc 4/1/0 pause 9 ms, alloc 12.8 MB/s, gen0 at last gc 28.00 MB, promoted 0.90 MB; "
            f"frames=60 schedule=0 wait 1.1ms batches 8; scene 1 for {elapsed:.1f} s"
        )
    return "\n".join(lines) + "\n"


SAMPLE_PERF_LOG_PID_4200 = _render_stock_benchmark_log(4200)


class TestApkIdentityHashAndSigningVerification(unittest.TestCase):
    """CA-002-R1 & CA-002-R2 Finding #1: Pre-installation APK package ID, digest, and cryptographic lab signing."""

    def test_valid_lab_apk_manifest_digest_and_v2_cert_passes_before_install(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            lab_paths = LabPaths(lab_home=base / "lab")
            staged = _stage_verified_lab_apk_and_sdk_tools(lab_paths)
            apk_file = staged["apk_path"]
            assert isinstance(apk_file, Path)
            cert_sha = str(staged["cert_sha256"])

            self.assertEqual(extract_apk_manifest_package(apk_file), DEFAULT_TEST_PACKAGE)
            self.assertEqual(extract_apk_signing_cert_sha256s(apk_file), [cert_sha])

            fake = FakeCommandRunner(
                installed_apk_bytes=bytes(staged["apk_bytes"]),  # type: ignore[arg-type]
                installed_cert_sha256=cert_sha,
            )
            adb = SafeAdbClient("adb", policy=SafetyPolicy(authorize_device_writes=True), runner=fake)
            res = adb.install_test_apk(
                "PHYS_DEV_01",
                apk_file,
                DEFAULT_TEST_PACKAGE,
                build_manifest_path=staged["manifest_path"],  # type: ignore[arg-type]
                apksigner_binary=staged["apksigner_path"],  # type: ignore[arg-type]
                aapt2_binary=staged["aapt2_path"],  # type: ignore[arg-type]
            )
            self.assertEqual(res.returncode, 0)
            self.assertEqual(sum(1 for c in fake.calls if "install" in c), 1)

    def test_wrong_manifest_package_rejected_before_adb_install(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            for wrong_pkg in ("com.local.waylith.port", "com.example.unrelated"):
                apk_bytes, cert_sha = _build_synthetic_apk_bytes(wrong_pkg)
                assert cert_sha is not None
                apk_file = base / f"{wrong_pkg}.apk"
                apk_file.write_bytes(apk_bytes)
                apk_sha = f"sha256:{sha256_file(apk_file)}"

                fake = FakeCommandRunner()
                adb = SafeAdbClient("adb", policy=SafetyPolicy(authorize_device_writes=True), runner=fake)
                with self.assertRaises((PermissionError, ValueError)):
                    adb.install_test_apk(
                        "PHYS_DEV_01",
                        apk_file,
                        DEFAULT_TEST_PACKAGE,
                        expected_apk_sha256=apk_sha,
                        trusted_signing_cert_sha256=cert_sha,
                    )
                self.assertEqual(sum(1 for c in fake.calls if "install" in c), 0)

    def test_artifact_sha256_mismatch_and_missing_provenance_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            apk_bytes, cert_sha = _build_synthetic_apk_bytes(DEFAULT_TEST_PACKAGE)
            assert cert_sha is not None
            apk_file = base / "calab.apk"
            apk_file.write_bytes(apk_bytes)

            fake = FakeCommandRunner()
            adb = SafeAdbClient("adb", policy=SafetyPolicy(authorize_device_writes=True), runner=fake)
            with self.assertRaises(PermissionError):
                adb.install_test_apk("PHYS_DEV_01", apk_file, DEFAULT_TEST_PACKAGE)
            with self.assertRaises(PermissionError):
                adb.install_test_apk(
                    "PHYS_DEV_01",
                    apk_file,
                    DEFAULT_TEST_PACKAGE,
                    expected_apk_sha256="sha256:" + ("f" * 64),
                    trusted_signing_cert_sha256=cert_sha,
                )
            self.assertEqual(sum(1 for c in fake.calls if "install" in c), 0)

    def test_unsigned_apk_and_mismatched_signing_certificate_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            unsigned_bytes, _ = _build_synthetic_apk_bytes(DEFAULT_TEST_PACKAGE, signed_v2_cert_seed=None)
            unsigned_apk = base / "unsigned.apk"
            unsigned_apk.write_bytes(unsigned_bytes)
            unsigned_sha = f"sha256:{sha256_file(unsigned_apk)}"

            with self.assertRaises(ValueError):
                verify_apk_before_install(
                    unsigned_apk,
                    expected_package_id=DEFAULT_TEST_PACKAGE,
                    expected_apk_sha256=unsigned_sha,
                    trusted_signing_cert_sha256="sha256:" + ("a" * 64),
                    require_apksigner=False,
                    require_aapt2=False,
                )

            signed_bytes, actual_cert = _build_synthetic_apk_bytes(
                DEFAULT_TEST_PACKAGE, signed_v2_cert_seed=b"attacker-or-debug-key"
            )
            assert actual_cert is not None
            signed_apk = base / "wrong_cert.apk"
            signed_apk.write_bytes(signed_bytes)
            signed_sha = f"sha256:{sha256_file(signed_apk)}"

            with self.assertRaises(PermissionError):
                verify_apk_before_install(
                    signed_apk,
                    expected_package_id=DEFAULT_TEST_PACKAGE,
                    expected_apk_sha256=signed_sha,
                    trusted_signing_cert_sha256="sha256:" + ("b" * 64),
                    require_apksigner=False,
                    require_aapt2=False,
                )

            disagree_bytes, _ = _build_synthetic_apk_bytes(
                DEFAULT_TEST_PACKAGE,
                signed_v2_cert_seed=b"v2-key",
                signed_v3_cert_seed=b"different-v3-key",
            )
            disagree_apk = base / "disagree.apk"
            disagree_apk.write_bytes(disagree_bytes)
            with self.assertRaises(ValueError):
                extract_apk_signing_cert_sha256s(disagree_apk)

    def test_apksigner_and_aapt2_cross_checks_fail_closed(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            apk_bytes, cert_sha = _build_synthetic_apk_bytes(DEFAULT_TEST_PACKAGE)
            assert cert_sha is not None
            apk_file = base / "calab.apk"
            apk_file.write_bytes(apk_bytes)
            apk_sha = f"sha256:{sha256_file(apk_file)}"

            fake_apksigner = base / "apksigner"
            fake_apksigner.write_text("stub", encoding="utf-8")
            fake_aapt2 = base / "aapt2"
            fake_aapt2.write_text("stub", encoding="utf-8")

            bad_sig_runner = FakeCommandRunner(
                {
                    "dump badging": CommandResult(["aapt2"], 0, f"package: name='{DEFAULT_TEST_PACKAGE}'\n", "", 0.02),
                    "verify --print-certs": CommandResult(["apksigner"], 1, "", "DOES NOT VERIFY", 0.02),
                }
            )
            with self.assertRaises(PermissionError):
                verify_apk_before_install(
                    apk_file,
                    expected_package_id=DEFAULT_TEST_PACKAGE,
                    expected_apk_sha256=apk_sha,
                    trusted_signing_cert_sha256=cert_sha,
                    aapt2_binary=fake_aapt2,
                    apksigner_binary=fake_apksigner,
                    runner=bad_sig_runner,
                )

            bad_aapt_runner = FakeCommandRunner(
                {"dump badging": CommandResult(["aapt2"], 0, "package: name='com.local.waylith.port'\n", "", 0.02)}
            )
            with self.assertRaises(PermissionError):
                verify_apk_before_install(
                    apk_file,
                    expected_package_id=DEFAULT_TEST_PACKAGE,
                    expected_apk_sha256=apk_sha,
                    trusted_signing_cert_sha256=cert_sha,
                    aapt2_binary=fake_aapt2,
                    apksigner_binary=fake_apksigner,
                    runner=bad_aapt_runner,
                )

            raw_cert_hex = cert_sha.split(":", 1)[1]
            ok_runner = FakeCommandRunner(
                {
                    "dump badging": CommandResult(["aapt2"], 0, f"package: name='{DEFAULT_TEST_PACKAGE}'\n", "", 0.02),
                    "verify --print-certs": CommandResult(
                        ["apksigner"],
                        0,
                        f"Signer #1 certificate SHA-256 digest: {raw_cert_hex}\n",
                        "",
                        0.02,
                    ),
                }
            )
            ver = verify_apk_before_install(
                apk_file,
                expected_package_id=DEFAULT_TEST_PACKAGE,
                expected_apk_sha256=apk_sha,
                trusted_signing_cert_sha256=cert_sha,
                aapt2_binary=fake_aapt2,
                apksigner_binary=fake_apksigner,
                runner=ok_runner,
            )
            self.assertTrue(ver["aapt2_verified"])
            self.assertTrue(ver["apksigner_verified"])


class TestPackageSerialDeviceAndPathIsolation(unittest.TestCase):
    """CA-002-R1 Finding #1: Dedicated lab package, physical device/serial validation, paths, symlinks, and forwards."""

    def test_refuses_lab_home_inside_tracked_repo_and_restricts_to_dedicated_lab_package(self) -> None:
        with self.assertRaises(ValueError):
            assert_outside_repo(REPO_ROOT / ".device-lab", REPO_ROOT)
        for forbidden_pkg in (
            "com.local.waylith.port",
            "com.local.waylith.porttest",
            "com.example.thirdparty",
            "org.android.systemui",
            "com.local.waylith.port.calab_evil",
        ):
            with self.assertRaises(ValueError, msg=f"Package {forbidden_pkg!r} should have been rejected"):
                validate_test_package(forbidden_pkg)
            with self.assertRaises(ValueError):
                SafetyPolicy(test_package=forbidden_pkg)

        self.assertEqual(validate_test_package(DEFAULT_TEST_PACKAGE), DEFAULT_TEST_PACKAGE)
        self.assertEqual(
            validate_test_package("com.local.waylith.port.calab.exp1"),
            "com.local.waylith.port.calab.exp1",
        )

    def test_validates_explicit_serial_and_rejects_option_injection_and_emulators(self) -> None:
        for bad_serial in ("", "   ", "-e", "--help", "SER;id", "SER 1"):
            with self.assertRaises(ValueError):
                validate_adb_serial(bad_serial)
        with self.assertRaises(PermissionError):
            validate_adb_serial("emulator-5554")

        adb_empty = SafeAdbClient(
            "adb",
            runner=FakeCommandRunner({"devices -l": CommandResult(["adb"], 0, "List of devices attached\n\n", "", 0.01)}),
        )
        self.assertEqual(adb_empty.select_device()["status"], "LOCAL_REQUIRED")

        adb_unauth = SafeAdbClient(
            "adb",
            runner=FakeCommandRunner(
                {"devices -l": CommandResult(["adb"], 0, "List of devices attached\nABC123 unauthorized\n", "", 0.01)}
            ),
        )
        self.assertEqual(adb_unauth.select_device()["status"], "BLOCKED")

        adb_emu = SafeAdbClient(
            "adb",
            runner=FakeCommandRunner(
                {"devices -l": CommandResult(["adb"], 0, "List of devices attached\nemulator-5554 device\n", "", 0.01)}
            ),
        )
        self.assertEqual(adb_emu.select_device()["status"], "BLOCKED")

        multi_out = "List of devices attached\nDEV1 device model:Pixel\nDEV2 device model:OnePlus\n"
        adb_multi = SafeAdbClient(
            "adb", runner=FakeCommandRunner({"devices -l": CommandResult(["adb"], 0, multi_out, "", 0.01)})
        )
        self.assertEqual(adb_multi.select_device()["status"], "BLOCKED")
        sel_explicit = adb_multi.select_device("DEV2")
        self.assertTrue(sel_explicit["ok"])
        self.assertEqual(sel_explicit["serial_redacted"], redact_serial("DEV2"))

        emu_props = _physical_device_adb_responses("FAKE_QEMU_1")
        emu_props["getprop ro.kernel.qemu"] = CommandResult([], 0, "1\n", "", 0.01)
        emu_profile = SafeAdbClient("adb", runner=FakeCommandRunner(emu_props)).discover_device_profile("FAKE_QEMU_1")
        self.assertFalse(emu_profile.is_physical_device)
        self.assertTrue(len(validate_physical_device_profile(emu_profile)) > 0)

        incomplete_profile = DeviceProfile(
            serial_redacted=redact_serial("DEV_X"),
            state="device",
            model="Phone",
            manufacturer="OEM",
            soc="SoC",
            cpu_abi="x86_64",
            supported_abis=["x86_64"],
            android_version="14",
            sdk_int=34,
            ram_mib=None,
            storage_free_mib=10000,
            gpu_model=None,
            gpu_driver_version=None,
            vulkan_api_version=None,
            arm64_compatible=False,
            sdk_compatible=True,
            mali_g720_risk_detected=False,
        )
        self.assertFalse(incomplete_profile.is_physical_device)
        self.assertGreaterEqual(len(validate_physical_device_profile(incomplete_profile)), 3)

    def test_remote_path_normalization_rejects_traversal_control_chars_metacharacters_and_unowned_files(self) -> None:
        base_prefix = f"/sdcard/Android/data/{DEFAULT_TEST_PACKAGE}/files"
        unsafe_paths = [
            f"{base_prefix}/../com.local.waylith.port/files/game/agent.txt",
            f"{base_prefix}/game/./agent.txt",
            f"{base_prefix}//game/agent.txt",
            f"{base_prefix}/game/agent.txt\x00",
            f"{base_prefix}/game/agent.txt\nrm -rf /",
            f"{base_prefix}/game/agent.txt;id",
            f"{base_prefix}\\game\\agent.txt",
            f"{base_prefix}/game/$(whoami).txt",
            "/sdcard/Android/data/com.local.waylith.port/files/game/agent.txt",
            f"{base_prefix}/game/Assembly-CSharp.dll",
            f"{base_prefix}/{RIMWORLD_DATA_REL}/Saves/MyPersonalColony.rws",
        ]
        for bad_path in unsafe_paths:
            for purpose in ("push", "remove", "pull"):
                with self.assertRaises(PermissionError, msg=f"Failed to reject {bad_path!r} for {purpose}"):
                    normalize_and_validate_remote_path(bad_path, DEFAULT_TEST_PACKAGE, purpose=purpose)  # type: ignore[arg-type]

        norm, rel = normalize_and_validate_remote_path(
            f"{base_prefix}/game/agent.txt", DEFAULT_TEST_PACKAGE, purpose="remove"
        )
        self.assertEqual(rel, "game/agent.txt")
        self.assertTrue(norm.endswith("/files/game/agent.txt"))

        save_norm, save_rel = normalize_and_validate_remote_path(
            f"{base_prefix}/{RIMWORLD_DATA_REL}/Saves/ca_lab_tier10.rws",
            DEFAULT_TEST_PACKAGE,
            purpose="push",
        )
        self.assertTrue(save_rel.endswith("Saves/ca_lab_tier10.rws"))
        self.assertTrue(save_norm.endswith("Saves/ca_lab_tier10.rws"))

        log_path = f"{base_prefix}/logs/stderr.txt"
        normalize_and_validate_remote_path(log_path, DEFAULT_TEST_PACKAGE, purpose="pull")
        with self.assertRaises(PermissionError):
            normalize_and_validate_remote_path(log_path, DEFAULT_TEST_PACKAGE, purpose="remove")
        with self.assertRaises(PermissionError):
            normalize_and_validate_remote_path(log_path, DEFAULT_TEST_PACKAGE, purpose="push")

        fake = FakeCommandRunner()
        adb = SafeAdbClient("adb", policy=SafetyPolicy(authorize_device_writes=True), runner=fake)
        adb.remove_isolated_file("SER1", f"{base_prefix}/game/agent.txt", DEFAULT_TEST_PACKAGE)
        rm_calls = [c for c in fake.calls if "rm" in c]
        self.assertEqual(len(rm_calls), 1)
        self.assertIn("--", rm_calls[0])
        self.assertNotIn("-rf", rm_calls[0])

    def test_remote_symlink_and_mount_escape_checks_fail_closed(self) -> None:
        base_prefix = f"/sdcard/Android/data/{DEFAULT_TEST_PACKAGE}/files"
        target = f"{base_prefix}/game/agent.txt"

        symlink_adb = SafeAdbClient(
            "adb",
            policy=SafetyPolicy(authorize_device_writes=True),
            runner=FakeCommandRunner({"shell test -L": CommandResult([], 0, "", "", 0.01)}),
        )
        with self.assertRaises(PermissionError):
            symlink_adb.remove_isolated_file("SER1", target, DEFAULT_TEST_PACKAGE)

        escaped_adb = SafeAdbClient(
            "adb",
            policy=SafetyPolicy(authorize_device_writes=True),
            runner=FakeCommandRunner(
                {
                    "shell realpath -m": CommandResult(
                        [], 0, "/storage/emulated/0/Android/data/com.local.waylith.port/files/game/agent.txt\n", "", 0.01
                    )
                }
            ),
        )
        with self.assertRaises(PermissionError):
            escaped_adb.remove_isolated_file("SER1", target, DEFAULT_TEST_PACKAGE)

        empty_rp_adb = SafeAdbClient(
            "adb",
            policy=SafetyPolicy(authorize_device_writes=True),
            runner=FakeCommandRunner({"shell realpath -m": CommandResult([], 0, "\n", "", 0.01)}),
        )
        with self.assertRaises(PermissionError):
            empty_rp_adb.remove_isolated_file("SER1", target, DEFAULT_TEST_PACKAGE)

    def test_typed_readonly_adb_surface_has_no_arbitrary_shell_and_guards_adb_forwards(self) -> None:
        self.assertFalse(hasattr(SafeAdbClient, "shell_read"))
        ro_adb = SafeAdbClient("adb", policy=SafetyPolicy(authorize_device_writes=False), runner=FakeCommandRunner())
        with self.assertRaises(ValueError):
            ro_adb.get_prop("SER1", "persist.sys.timezone;id")
        with self.assertRaises(PermissionError):
            ro_adb.launch_test_app("SER1", DEFAULT_TEST_PACKAGE)
        with self.assertRaises(PermissionError):
            ro_adb.forward_loopback_port("SER1", 18765, 18765)
        with self.assertRaises(PermissionError):
            ro_adb.remove_forward("SER1", 18765)

        with tempfile.TemporaryDirectory() as tmp:
            forwards_file = Path(tmp) / "owned_forwards.json"
            collision_runner = FakeCommandRunner(
                {"forward --list": CommandResult([], 0, "SER1 tcp:18765 tcp:9999\n", "", 0.01)}
            )
            adb_collision = SafeAdbClient(
                "adb",
                policy=SafetyPolicy(authorize_device_writes=True),
                runner=collision_runner,
                owned_forwards_file=forwards_file,
            )
            with self.assertRaises(PermissionError):
                adb_collision.forward_loopback_port("SER1", 18765, 18765)
            with self.assertRaises(PermissionError):
                adb_collision.remove_forward("SER1", 18765)

            active_forwards: list[str] = []

            def _fwd_handler(cmd: list[str]) -> CommandResult | None:
                if "forward" in cmd and "--list" in cmd:
                    return CommandResult(cmd, 0, "\n".join(active_forwards) + ("\n" if active_forwards else ""), "", 0.01)
                if "forward" in cmd and "--no-rebind" in cmd:
                    active_forwards.append(f"SER1 {cmd[-2]} {cmd[-1]}")
                    return CommandResult(cmd, 0, "", "", 0.01)
                if "forward" in cmd and "--remove" in cmd:
                    active_forwards.clear()
                    return CommandResult(cmd, 0, "", "", 0.01)
                return None

            runner1 = FakeCommandRunner(handler=_fwd_handler)
            adb1 = SafeAdbClient(
                "adb",
                policy=SafetyPolicy(authorize_device_writes=True),
                runner=runner1,
                owned_forwards_file=forwards_file,
            )
            adb1.forward_loopback_port("SER1", 18770, 18770)
            self.assertTrue(any("--no-rebind" in c for c in runner1.calls))
            self.assertTrue(forwards_file.is_file())

            adb2 = SafeAdbClient(
                "adb",
                policy=SafetyPolicy(authorize_device_writes=True),
                runner=FakeCommandRunner(handler=_fwd_handler),
                owned_forwards_file=forwards_file,
            )
            adb2.remove_forward("SER1", 18770)
            self.assertEqual(active_forwards, [])


class TestThermalFailClosedCeilingsAndResilientCleanup(unittest.TestCase):
    """CA-002-R1 Finding #2: Fail-closed thermal monitoring, non-relaxable safety ceilings, and resilient multi-resource cleanup."""

    def test_missing_or_out_of_bounds_thermal_readings_fail_closed(self) -> None:
        policy = SafetyPolicy()
        invalid_snapshots = [
            ThermalSnapshot(thermal_status=None, battery_temp_celsius=30.0, usb_powered=True, charge_counter_uah=None),
            ThermalSnapshot(thermal_status=0, battery_temp_celsius=None, usb_powered=True, charge_counter_uah=None),
            ThermalSnapshot(thermal_status=None, battery_temp_celsius=None, usb_powered=None, charge_counter_uah=None),
            ThermalSnapshot(thermal_status=8, battery_temp_celsius=30.0, usb_powered=True, charge_counter_uah=None),
            ThermalSnapshot(thermal_status=0, battery_temp_celsius=-5.0, usb_powered=True, charge_counter_uah=None),
            ThermalSnapshot(thermal_status=0, battery_temp_celsius=120.0, usb_powered=True, charge_counter_uah=None),
        ]
        for snap in invalid_snapshots:
            valid, _ = snap.monitoring_valid()
            self.assertFalse(valid, msg=f"Snapshot {snap} should be invalid")
            self.assertTrue(snap.is_unsafe(policy)[0], msg=f"Snapshot {snap} must fail closed on is_unsafe")
            self.assertTrue(
                snap.exceeds_start_envelope(policy)[0],
                msg=f"Snapshot {snap} must fail closed on exceeds_start_envelope",
            )
            self.assertTrue(check_thermal_guard(snap, policy, is_start=True)["abort_required"])
            self.assertTrue(check_thermal_guard(snap, policy, is_start=False)["abort_required"])

        parsed_missing = parse_thermal_and_battery("", "")
        self.assertTrue(check_thermal_guard(parsed_missing, policy, is_start=False)["abort_required"])

    def test_non_relaxable_safety_policy_ceilings_and_command_timeouts(self) -> None:
        with self.assertRaises(ValueError):
            SafetyPolicy(max_start_temp_c=34.5)
        with self.assertRaises(ValueError):
            SafetyPolicy(max_run_temp_c=43.5)
        with self.assertRaises(ValueError):
            SafetyPolicy(severe_thermal_status=4)
        with self.assertRaises(ValueError):
            SafetyPolicy(command_timeout_s=301.0)
        strict_policy = SafetyPolicy(max_start_temp_c=32.0, max_run_temp_c=40.0, severe_thermal_status=2)
        self.assertEqual(strict_policy.max_start_temp_c, 32.0)

        runner = SubprocessRunner()
        res = runner.run([sys.executable, "-c", "import time; time.sleep(5)"], timeout=0.4)
        self.assertTrue(res.timed_out)
        self.assertEqual(res.returncode, 124)

    def test_execute_cleanup_plan_and_agent_session_attempt_all_owned_resources_on_partial_failures(self) -> None:
        attempted: list[str] = []

        def _raise_err() -> None:
            attempted.append("step1_raise")
            raise RuntimeError("transport glitch")

        def _nonzero_rc() -> CommandResult:
            attempted.append("step2_rc1")
            return CommandResult(["adb"], 1, "", "rm failed", 0.01)

        def _timed_out() -> CommandResult:
            attempted.append("step3_timeout")
            return CommandResult(["adb"], 124, "", "timeout", 5.0, timed_out=True)

        def _succeed() -> CommandResult:
            attempted.append("step4_ok")
            return CommandResult(["adb"], 0, "", "", 0.01)

        plan_res = execute_cleanup_plan(
            [
                ("step1", _raise_err),
                ("step2", _nonzero_rc),
                ("step3", _timed_out),
                ("step4", _succeed),
            ]
        )
        self.assertFalse(plan_res["ok"])
        self.assertEqual(attempted, ["step1_raise", "step2_rc1", "step3_timeout", "step4_ok"])
        self.assertEqual(plan_res["completed"], ["step4"])
        self.assertEqual(len(plan_res["errors"]), 3)

        active_fwd = ["SER1 tcp:18766 tcp:18766"]

        def _partial_fail_handler(cmd: list[str]) -> CommandResult | None:
            joined = " ".join(cmd)
            if "forward --list" in joined:
                return CommandResult(cmd, 0, "\n".join(active_fwd) + "\n" if "--launched" in active_fwd else "", "", 0.01)
            if "forward --no-rebind" in joined:
                active_fwd.append("--launched")
                return CommandResult(cmd, 0, "", "", 0.01)
            if "rm -f --" in joined and "agent.txt" in joined:
                return CommandResult(cmd, 1, "", "simulated rm failure", 0.01)
            if "forward --remove tcp:18766" in joined:
                active_fwd.clear()
                return CommandResult(cmd, 0, "", "", 0.01)
            return None

        runner = FakeCommandRunner(handler=_partial_fail_handler)
        adb = SafeAdbClient("adb", policy=SafetyPolicy(authorize_device_writes=True), runner=runner)
        session = AgentSession(adb, serial="SER1", package_id=DEFAULT_TEST_PACKAGE, local_port=18766, remote_port=18766)
        with self.assertRaises(RuntimeError):
            with session:
                raise RuntimeError("simulated mid-session failure")

        self.assertEqual(active_fwd, [])
        self.assertTrue(any("agent.txt" in err for err in session.cleanup_errors))

    def test_mid_run_thermal_loss_and_cancellation_stop_owned_process_and_clean_all_resources(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            lab_paths = LabPaths(lab_home=base / "lab")
            staged = _stage_verified_lab_apk_and_sdk_tools(lab_paths)
            save_file = base / "ca_lab_tier10.rws"
            save_file.write_text(VALID_MINIMAL_RWS_XML, encoding="utf-8")

            base_props = _physical_device_adb_responses("PHYS_THERM_01")
            thermal_seq = [
                ("Current Status: 0\n", "  USB powered: true\n  temperature: 310\n"),
                ("Current Status: 1\n", "  USB powered: true\n  temperature: 396\n"),
                ("", "  USB powered: true\n  temperature: 380\n"),
                ("Current Status: 0\n", "  USB powered: true\n  temperature: 350\n"),
            ]
            t_idx = {"i": 0, "running": False}

            def _mid_run_dropout_handler(cmd: list[str]) -> CommandResult | None:
                joined = " ".join(cmd)
                if "dumpsys thermalservice" in joined:
                    cur = thermal_seq[min(t_idx["i"], len(thermal_seq) - 1)][0]
                    return CommandResult(cmd, 0, cur, "", 0.01)
                if "dumpsys battery" in joined:
                    cur = thermal_seq[min(t_idx["i"], len(thermal_seq) - 1)][1]
                    t_idx["i"] += 1
                    return CommandResult(cmd, 0, cur, "", 0.01)
                if "am start -n" in joined:
                    t_idx["running"] = True
                    return CommandResult(cmd, 0, "Starting: Intent\n", "", 0.01)
                if "am force-stop" in joined:
                    t_idx["running"] = False
                    return CommandResult(cmd, 0, "", "", 0.01)
                if "shell pidof" in joined:
                    return CommandResult(cmd, 0, "5501\n" if t_idx["running"] else "", "", 0.01)
                return None

            runner = FakeCommandRunner(
                responses=base_props,
                handler=_mid_run_dropout_handler,
                installed_apk_bytes=bytes(staged["apk_bytes"]),  # type: ignore[arg-type]
                installed_cert_sha256=str(staged["cert_sha256"]),
            )
            policy = SafetyPolicy(authorize_device_writes=True)
            adb = SafeAdbClient("adb", policy=policy, runner=runner)
            res = run_benchmark_workflow(
                adb,
                lab_paths=lab_paths,
                policy=policy,
                serial="PHYS_THERM_01",
                scenario_id="ca002-thermal-dropout",
                scenario_category="normal_operation",
                population_tier=10,
                save_name="ca_lab_tier10",
                save_file=save_file,
                repeats=1,
                warmup_seconds=5.0,
                measurement_seconds=10.0,
                poll_interval_s=0.05,
                repo_root=REPO_ROOT,
                sleep_fn=lambda _s: None,
            )
            self.assertFalse(res["ok"])
            self.assertEqual(res["status"], "BLOCKED")
            self.assertTrue(res["aborted_for_thermal"])
            self.assertEqual(res["trials"][0]["thermal_peak_celsius"], 39.6)
            joined_calls = [" ".join(c) for c in runner.calls]
            self.assertTrue(any(f"am force-stop {DEFAULT_TEST_PACKAGE}" in c for c in joined_calls))
            self.assertTrue(any("perftest.txt" in c and "rm -f --" in c for c in joined_calls))
            self.assertTrue(any("mobile.txt" in c and "rm -f --" in c for c in joined_calls))

            cancel_state = {"running": False}
            cancel_calls: list[str] = []

            def _interrupt_sleep(_s: float) -> None:
                raise KeyboardInterrupt()

            def _cancel_handler(cmd: list[str]) -> CommandResult | None:
                joined = " ".join(cmd)
                cancel_calls.append(joined)
                if "dumpsys thermalservice" in joined:
                    return CommandResult(cmd, 0, "Current Status: 0\n", "", 0.01)
                if "dumpsys battery" in joined:
                    return CommandResult(cmd, 0, "  USB powered: true\n  temperature: 305\n", "", 0.01)
                if "am start -n" in joined:
                    cancel_state["running"] = True
                    return CommandResult(cmd, 0, "Starting: Intent\n", "", 0.01)
                if "am force-stop" in joined:
                    cancel_state["running"] = False
                    return CommandResult(cmd, 0, "", "", 0.01)
                if "shell pidof" in joined:
                    return CommandResult(cmd, 0, "5502\n" if cancel_state["running"] else "", "", 0.01)
                return None

            cancel_adb = SafeAdbClient(
                "adb",
                policy=policy,
                runner=FakeCommandRunner(
                    responses=base_props,
                    handler=_cancel_handler,
                    installed_apk_bytes=bytes(staged["apk_bytes"]),  # type: ignore[arg-type]
                    installed_cert_sha256=str(staged["cert_sha256"]),
                ),
            )
            res_cancel = run_benchmark_workflow(
                cancel_adb,
                lab_paths=lab_paths,
                policy=policy,
                serial="PHYS_THERM_01",
                scenario_id="ca002-cancel",
                scenario_category="normal_operation",
                population_tier=10,
                save_name="ca_lab_tier10",
                save_file=save_file,
                repeats=1,
                warmup_seconds=5.0,
                measurement_seconds=10.0,
                poll_interval_s=0.05,
                repo_root=REPO_ROOT,
                sleep_fn=_interrupt_sleep,
            )
            self.assertFalse(res_cancel["ok"])
            self.assertTrue(res_cancel["cancelled"])
            self.assertTrue(any(f"am force-stop {DEFAULT_TEST_PACKAGE}" in c for c in cancel_calls))
            self.assertTrue(any("perftest.txt" in c and "rm -f --" in c for c in cancel_calls))


class TestTruthfulStockAndModSmokeWorkflow(unittest.TestCase):
    """CA-002-R1 & CA-002-R2 Finding #3: Truthful stock vs smoke-mod configuration, pre-launch RPC, and save/load round-trip."""

    def test_smoke_workflow_separates_missing_local_prerequisites_and_never_claims_verified_from_ping_alone(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            lab_paths = LabPaths(lab_home=base / "lab")
            policy = SafetyPolicy(authorize_device_writes=True)
            adb = SafeAdbClient("adb", policy=policy, runner=FakeCommandRunner(_physical_device_adb_responses()))

            missing_res = run_smoke_workflow(
                adb,
                lab_paths=lab_paths,
                policy=policy,
                serial="PHYS_ARM64_01",
                with_smoke_mod=True,
                dry_run=False,
                repo_root=REPO_ROOT,
            )
            self.assertFalse(missing_res["ok"])
            self.assertEqual(missing_res["status"], "LOCAL_REQUIRED")
            self.assertGreaterEqual(len(missing_res["missing_local_prerequisites"]), 2)
            self.assertEqual(missing_res["substeps"]["mod_configuration"]["status"], "LOCAL_REQUIRED")
            self.assertEqual(missing_res["substeps"]["save_load_roundtrip"]["status"], "LOCAL_REQUIRED")

    def test_stock_and_smoke_mod_end_to_end_save_load_roundtrip_and_marker_verification(self) -> None:
        for with_smoke_mod, inject_contaminating_marker in ((False, False), (True, False), (False, True)):
            with self.subTest(with_smoke_mod=with_smoke_mod, contaminate=inject_contaminating_marker):
                with tempfile.TemporaryDirectory() as tmp:
                    base = Path(tmp)
                    lab_paths = LabPaths(lab_home=base / "lab")
                    staged = _stage_verified_lab_apk_and_sdk_tools(lab_paths)
                    seed_save = base / "ca_lab_smoke_seed.rws"
                    seed_save.write_text(VALID_MINIMAL_RWS_XML, encoding="utf-8")

                    if with_smoke_mod:
                        mod_dir = lab_paths.staging_dir / "mods" / "ColonyAutonomy.SmokeTest"
                        (mod_dir / "About").mkdir(parents=True)
                        (mod_dir / "1.7" / "Assemblies").mkdir(parents=True)
                        (mod_dir / "About" / "About.xml").write_text("<ModMetaData/>", encoding="utf-8")
                        (mod_dir / "1.7" / "Assemblies" / "ColonyAutonomy.SmokeTest.dll").write_bytes(
                            _build_minimal_pe_dll_bytes(b"ColonyAutonomy.SmokeTest")
                        )

                    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
                    srv.bind(("127.0.0.1", 0))
                    port = srv.getsockname()[1]
                    srv.listen(16)
                    srv.settimeout(0.2)

                    run_pid = 7102
                    sim_state: dict[str, object] = {
                        "launched": False,
                        "agent_staged_before_launch": False,
                        "perftest_staged_before_launch": False,
                        "expected_token": "",
                        "program": "Entry",
                        "modsconfig_pushed": "",
                        "log_lines": [],
                        "stop_server": False,
                    }
                    fake_runner_ref: list[FakeCommandRunner] = []

                    def _agent_server() -> None:
                        while not sim_state["stop_server"]:
                            try:
                                conn, _ = srv.accept()
                            except TimeoutError:
                                continue
                            except OSError:
                                break
                            with conn:
                                raw = conn.recv(4096).decode("utf-8", errors="replace").strip()
                                if not raw or not sim_state["launched"]:
                                    continue
                                req = json.loads(raw)
                                if req.get("token") != sim_state["expected_token"]:
                                    resp: dict[str, object] = {"ok": False, "error": "unauthorized token"}
                                elif req["cmd"] == "ping":
                                    resp = {"ok": True, "program": sim_state["program"], "loading": False, "frame": 120}
                                elif req["cmd"] == "state":
                                    resp = {
                                        "ok": True,
                                        "program": sim_state["program"],
                                        "ticks": 142500 if sim_state["program"] == "Playing" else 0,
                                        "map": (
                                            {
                                                "index": 0,
                                                "sizeX": 250,
                                                "sizeZ": 250,
                                                "label": "Temperate Forest",
                                                "date": "6th of Aprimay, 5500",
                                            }
                                            if sim_state["program"] == "Playing"
                                            else None
                                        ),
                                    }
                                elif req["cmd"] == "speed":
                                    resp = {"ok": True, "speed": "Paused"}
                                elif req["cmd"] == "save":
                                    sname = req["args"]["name"]
                                    if fake_runner_ref:
                                        save_key = (
                                            f"/storage/emulated/0/Android/data/{DEFAULT_TEST_PACKAGE}/files/"
                                            f"{RIMWORLD_DATA_REL}/Saves/{sname}.rws"
                                        )
                                        fake_runner_ref[0].remote_fs[save_key] = VALID_MINIMAL_RWS_XML.encode("utf-8")
                                    resp = {"ok": True, "saved": sname}
                                else:
                                    resp = {"ok": False, "error": "unknown cmd"}
                                conn.sendall((json.dumps(resp) + "\n").encode("utf-8"))

                    srv_thread = threading.Thread(target=_agent_server, daemon=True)
                    srv_thread.start()

                    base_props = _physical_device_adb_responses("PHYS_SMOKE_01")
                    active_forwards: list[str] = []

                    def _smoke_adb_handler(cmd: list[str]) -> CommandResult | None:
                        joined = " ".join(cmd)
                        log_lines = sim_state["log_lines"]
                        assert isinstance(log_lines, list)
                        if "dumpsys thermalservice" in joined:
                            return CommandResult(cmd, 0, "Current Status: 0\n", "", 0.01)
                        if "dumpsys battery" in joined:
                            return CommandResult(cmd, 0, "  USB powered: true\n  temperature: 308\n", "", 0.01)
                        if "forward --list" in joined:
                            return CommandResult(
                                cmd, 0, "\n".join(active_forwards) + ("\n" if active_forwards else ""), "", 0.01
                            )
                        if "forward --no-rebind" in joined:
                            active_forwards.append(f"PHYS_SMOKE_01 {cmd[-2]} {cmd[-1]}")
                            return CommandResult(cmd, 0, "", "", 0.01)
                        if "forward --remove" in joined:
                            active_forwards.clear()
                            return CommandResult(cmd, 0, "", "", 0.01)
                        if len(cmd) >= 6 and cmd[3] == "push":
                            local_src = Path(cmd[4])
                            remote_dst = cmd[5]
                            if remote_dst.endswith("/game/agent.txt"):
                                parts = local_src.read_text(encoding="utf-8").strip().split()
                                sim_state["expected_token"] = parts[1]
                                if not sim_state["launched"]:
                                    sim_state["agent_staged_before_launch"] = True
                            elif remote_dst.endswith("/game/perftest.txt"):
                                if not sim_state["launched"]:
                                    sim_state["perftest_staged_before_launch"] = True
                            elif remote_dst.endswith("/Config/ModsConfig.xml"):
                                sim_state["modsconfig_pushed"] = local_src.read_text(encoding="utf-8")
                            elif remote_dst.endswith("/game/perfcmd.txt"):
                                txt = local_src.read_text(encoding="utf-8")
                                for line in txt.splitlines():
                                    if line.startswith("load="):
                                        sv = line.split("=", 1)[1].strip()
                                        sim_state["program"] = "Playing"
                                        log_lines.append(
                                            f"12-24 12:00:20.000  {run_pid}  7120 I port17  : [mobile] perf: loading the saved game {sv}"
                                        )
                                        if with_smoke_mod or inject_contaminating_marker:
                                            log_lines.append(
                                                f"12-24 12:00:21.000  {run_pid}  7120 I port17  : [CA-SmokeTest] game_finalize_init program=Playing"
                                            )
                                        log_lines.append(
                                            f"12-24 12:00:22.000  {run_pid}  7120 I port17  : [mobile] perf: scene set (map 250x250, 5 pawns spawned, 3 colonists, speed Normal)"
                                        )
                                    elif line.startswith("menu=1"):
                                        sim_state["program"] = "Entry"
                                        log_lines.append(
                                            f"12-24 12:00:25.000  {run_pid}  7120 I port17  : [mobile] perf: back to the main menu"
                                        )
                            # Return None so FakeCommandRunner persists the pushed file in `remote_fs`!
                            return None
                        if "am start -n" in joined:
                            sim_state["launched"] = True
                            sim_state["program"] = "Entry"
                            if with_smoke_mod or inject_contaminating_marker:
                                log_lines.append(
                                    f"12-24 12:00:11.000  {run_pid}  7120 I port17  : "
                                    "[CA-SmokeTest] loaded version=0.1.0 runtime=10.0.12 rimworld=1.7.5028 rev893"
                                )
                            log_lines.append(
                                f"12-24 12:00:12.400  {run_pid}  7120 I port17  : "
                                "[mobile] main menu 12.4 s after the runtime started"
                            )
                            return CommandResult(cmd, 0, "Starting: Intent\n", "", 0.01)
                        if "am force-stop" in joined:
                            sim_state["launched"] = False
                            return CommandResult(cmd, 0, "", "", 0.01)
                        if "shell pidof" in joined:
                            return CommandResult(cmd, 0, f"{run_pid}\n" if sim_state["launched"] else "", "", 0.01)
                        if f"--pid={run_pid}" in joined and "logcat" in joined:
                            return CommandResult(cmd, 0, "\n".join(log_lines) + "\n", "", 0.01)
                        if "dumpsys activity exit-info" in joined:
                            exit_txt = (
                                f"  ApplicationExitInfo #0:\n"
                                f"    timestamp=2026-12-24 12:01:00.000 pid={run_pid} realUid=10245\n"
                                f"    process={DEFAULT_TEST_PACKAGE} reason=10 (USER REQUESTED) status=0\n"
                            )
                            return CommandResult(cmd, 0, exit_txt, "", 0.01)
                        return None

                    try:
                        policy = SafetyPolicy(authorize_device_writes=True)
                        fake_runner = FakeCommandRunner(
                            responses=base_props,
                            handler=_smoke_adb_handler,
                            installed_apk_bytes=bytes(staged["apk_bytes"]),  # type: ignore[arg-type]
                            installed_cert_sha256=str(staged["cert_sha256"]),
                        )
                        fake_runner_ref.append(fake_runner)
                        adb = SafeAdbClient(
                            "adb",
                            policy=policy,
                            runner=fake_runner,
                            owned_forwards_file=lab_paths.owned_forwards_file,
                        )
                        smoke_res = run_smoke_workflow(
                            adb,
                            lab_paths=lab_paths,
                            policy=policy,
                            serial="PHYS_SMOKE_01",
                            with_smoke_mod=with_smoke_mod,
                            seed_save_file=seed_save,
                            local_port=port,
                            poll_interval_s=0.05,
                            repo_root=REPO_ROOT,
                            sleep_fn=lambda _s: None,
                        )
                    finally:
                        sim_state["stop_server"] = True
                        srv_thread.join(timeout=2.0)
                        srv.close()

                    self.assertTrue(sim_state["agent_staged_before_launch"])
                    self.assertTrue(sim_state["perftest_staged_before_launch"])
                    self.assertEqual(active_forwards, [])

                    if inject_contaminating_marker:
                        self.assertFalse(smoke_res["ok"])
                        self.assertEqual(smoke_res["status"], "BLOCKED")
                        self.assertEqual(smoke_res["substeps"]["smoke_mod_markers"]["status"], "BLOCKED")
                    else:
                        self.assertTrue(smoke_res["ok"], msg=f"Unexpected smoke blockers: {smoke_res['blockers']}")
                        self.assertEqual(smoke_res["status"], "LOCAL_VERIFIED")
                        self.assertTrue(smoke_res["save_roundtrip_verified"])
                        self.assertEqual(smoke_res["startup_ms"], 12400.0)
                        self.assertIn("<version>1.7.5028 rev893</version>", str(sim_state["modsconfig_pushed"]))
                        self.assertNotIn("1.7.4998", str(sim_state["modsconfig_pushed"]))
                        if with_smoke_mod:
                            self.assertIn("thisisnotflag.colonyautonomy.smoketest", str(sim_state["modsconfig_pushed"]))
                            self.assertGreaterEqual(smoke_res["smoke_mod_markers"]["game_finalize_init_count"], 2)
                        else:
                            self.assertNotIn(
                                "thisisnotflag.colonyautonomy.smoketest", str(sim_state["modsconfig_pushed"])
                            )
                            self.assertFalse(smoke_res["smoke_mod_markers"]["mod_loaded"])


class TestBenchmarkDataIntegrityAndRedactedExport(unittest.TestCase):
    """CA-002-R1 & CA-002-R2 Finding #4: Multi-repeat cooldown, live meminfo, PID scoping, honest stats, exit-info, and bound redaction."""

    def test_multi_repeat_benchmark_cooldown_settings_live_meminfo_and_pid_scoped_logs(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            lab_paths = LabPaths(lab_home=base / "lab")
            staged = _stage_verified_lab_apk_and_sdk_tools(lab_paths)
            apk_sha = str(staged["apk_sha256"])
            cert_sha = str(staged["cert_sha256"])
            save_file = base / "ca_lab_baseline_10p.rws"
            save_file.write_text(VALID_MINIMAL_RWS_XML, encoding="utf-8")

            expected_ca_commit = "89f768be7e9a68e360fa066245ff0734d3d0fcfb"
            pinned_upstream_commit = str(load_port17_lock(REPO_ROOT)["pinned_commit_sha"])
            base_props = _physical_device_adb_responses("PHYS_BENCH_01", ca_commit=expected_ca_commit)

            state: dict[str, object] = {
                "launch_idx": 0,
                "running": False,
                "current_pid": 0,
                "cooldown_polls_remaining": 0,
                "mid_run_poll": 0,
                "meminfo_captured_while_running_count": 0,
                "mobile_pushes": [],
                "perftest_pushes": [],
                "last_loaded_save": "ca_lab_baseline_10p",
            }

            def _bench_handler(cmd: list[str]) -> CommandResult | None:
                joined = " ".join(cmd)
                if "dumpsys thermalservice" in joined:
                    return CommandResult(cmd, 0, "Current Status: 0\n", "", 0.01)
                if "dumpsys battery" in joined:
                    if not state["running"] and int(state["cooldown_polls_remaining"]) > 0:  # type: ignore[arg-type]
                        state["cooldown_polls_remaining"] = int(state["cooldown_polls_remaining"]) - 1  # type: ignore[arg-type]
                        return CommandResult(
                            cmd, 0, "  USB powered: true\n  temperature: 362\n  Charge counter: 4000000\n", "", 0.01
                        )
                    if state["running"]:
                        state["mid_run_poll"] = int(state["mid_run_poll"]) + 1  # type: ignore[arg-type]
                        temp_tenths = 394 if int(state["mid_run_poll"]) % 2 == 1 else 360  # type: ignore[arg-type]
                        return CommandResult(
                            cmd,
                            0,
                            f"  USB powered: true\n  temperature: {temp_tenths}\n  Charge counter: 4000000\n",
                            "",
                            0.01,
                        )
                    return CommandResult(
                        cmd, 0, "  USB powered: true\n  temperature: 325\n  Charge counter: 4000000\n", "", 0.01
                    )
                if len(cmd) >= 6 and cmd[3] == "push":
                    src, dst = Path(cmd[4]), cmd[5]
                    if dst.endswith("/game/mobile.txt"):
                        state["mobile_pushes"].append(src.read_text(encoding="utf-8"))  # type: ignore[union-attr]
                    elif dst.endswith("/game/perftest.txt"):
                        pt_txt = src.read_text(encoding="utf-8")
                        state["perftest_pushes"].append(pt_txt)  # type: ignore[union-attr]
                        for ln in pt_txt.splitlines():
                            if ln.startswith("load "):
                                state["last_loaded_save"] = ln.split(" ", 1)[1].strip()
                    return None
                if "am start -n" in joined:
                    state["launch_idx"] = int(state["launch_idx"]) + 1  # type: ignore[arg-type]
                    state["current_pid"] = 4100 + int(state["launch_idx"])  # type: ignore[arg-type]
                    state["running"] = True
                    state["mid_run_poll"] = 0
                    return CommandResult(cmd, 0, "Starting: Intent\n", "", 0.01)
                if "am force-stop" in joined:
                    if state["running"]:
                        state["cooldown_polls_remaining"] = 2
                    state["running"] = False
                    return CommandResult(cmd, 0, "", "", 0.01)
                if "shell pidof" in joined:
                    return CommandResult(
                        cmd, 0, f"{state['current_pid']}\n" if state["running"] else "", "", 0.01
                    )
                if "dumpsys meminfo" in joined:
                    assert state["running"], "meminfo MUST be queried BEFORE force-stop while process is running!"
                    state["meminfo_captured_while_running_count"] = (
                        int(state["meminfo_captured_while_running_count"]) + 1  # type: ignore[arg-type]
                    )
                    pid = int(state["current_pid"])  # type: ignore[arg-type]
                    out = (
                        f"Applications Memory Usage (in Kilobytes):\n"
                        f"** MEMINFO in pid {pid} [{DEFAULT_TEST_PACKAGE}] **\n"
                        f"  Native Heap   512000\n"
                        f"  Graphics      262144\n"
                        f"TOTAL PSS:   2048000   TOTAL RSS:   2560000\n"
                    )
                    return CommandResult(cmd, 0, out, "", 0.01)
                if "dumpsys gfxinfo" in joined:
                    assert state["running"], "gfxinfo MUST be probed while process is running!"
                    return CommandResult(
                        cmd, 0, "---PROFILEDATA---\nFlags,IntendedVsync,Vsync\n---PROFILEDATA---\n", "", 0.01
                    )
                if "logcat" in joined and f"--pid={state['current_pid']}" in joined:
                    pid = int(state["current_pid"])  # type: ignore[arg-type]
                    log_txt = _render_stock_benchmark_log(pid, save_name=str(state["last_loaded_save"]), colonists=10)
                    return CommandResult(cmd, 0, log_txt, "", 0.01)
                if "dumpsys activity exit-info" in joined:
                    pid = int(state["current_pid"])  # type: ignore[arg-type]
                    out = (
                        f"  ApplicationExitInfo #0:\n"
                        f"    timestamp=2026-12-24 12:05:00.000 pid={pid}\n"
                        f"    process={DEFAULT_TEST_PACKAGE} reason=10 (USER REQUESTED) status=0\n"
                        f"  ApplicationExitInfo #1:\n"
                        f"    timestamp=2026-12-20 09:00:00.000 pid=999\n"
                        f"    process={DEFAULT_TEST_PACKAGE} reason=4 (CRASH) status=1\n"
                    )
                    return CommandResult(cmd, 0, out, "", 0.01)
                return None

            policy = SafetyPolicy(authorize_device_writes=True)
            fake_runner = FakeCommandRunner(
                responses=base_props,
                handler=_bench_handler,
                installed_apk_bytes=bytes(staged["apk_bytes"]),  # type: ignore[arg-type]
                installed_cert_sha256=cert_sha,
            )
            adb = SafeAdbClient("adb", policy=policy, runner=fake_runner)
            suite = run_benchmark_workflow(
                adb,
                lab_paths=lab_paths,
                policy=policy,
                serial="PHYS_BENCH_01",
                scenario_id="ca002-normal-10p",
                scenario_category="normal_operation",
                population_tier=10,
                save_name="ca_lab_baseline_10p",
                save_file=save_file,
                repeats=3,
                warmup_seconds=30.0,
                measurement_seconds=15.0,
                simulation_speed="3x",
                target_fps_cap=60,
                port17_schedule_mode="default",
                poll_interval_s=0.05,
                repo_root=REPO_ROOT,
                sleep_fn=lambda _s: None,
            )

            self.assertTrue(suite["ok"], msg=f"Unexpected benchmark blockers: {suite['blockers']}")
            self.assertEqual(suite["status"], "LOCAL_VERIFIED")
            self.assertEqual(suite["repeats_requested"], 3)
            self.assertEqual(suite["repeats_completed"], 3)
            self.assertEqual(state["launch_idx"], 3)
            self.assertEqual(state["meminfo_captured_while_running_count"], 3)
            self.assertEqual(len(state["mobile_pushes"]), 3)  # type: ignore[arg-type]
            self.assertTrue(all("frameRate=60" in m and "schedule=0" in m for m in state["mobile_pushes"]))  # type: ignore[union-attr]
            self.assertTrue(all("load ca_lab_bmk_" in p and "speed 3" in p for p in state["perftest_pushes"]))  # type: ignore[union-attr]

            t1 = suite["trials"][0]
            self.assertEqual(t1["thermal_peak_celsius"], 39.4)
            self.assertEqual(t1["meminfo"]["android_pss_mib"], 2000.0)
            self.assertTrue(t1["meminfo"]["captured_while_running"])
            self.assertEqual(t1["perf_summary"]["samples_steady_state"], 3)
            self.assertTrue(t1["perf_summary"]["continuity_valid"])
            self.assertEqual(t1["perf_summary"]["observed_fps_caps"], [60])

            repeat1_bundle = lab_paths.private_runs_dir / suite["run_id"] / "repeat_01"
            meta = {
                "report_id": "ca002-verified-trial1-10p",
                "generated_at_utc": "2026-12-24T12:10:00Z",
                "verification_status": "LOCAL_VERIFIED",
                "package_id": DEFAULT_TEST_PACKAGE,
                "artifact_sha256": apk_sha,
                "upstream_commit": pinned_upstream_commit,
                "ca_commit": expected_ca_commit,
                "rimworld_version": "1.7.5028",
                "dotnet_runtime_version": "10.0.12",
                "active_dlcs": [],
                "active_mods": [],
                "scenario_id": "ca002-normal-10p",
                "scenario_category": "normal_operation",
                "population_tier": 10,
                "pawn_count": 10,
                "animal_count": 0,
                "map_size": "250x250",
                "save_id_hash": suite["save_id_hash"],
                "simulation_speed": "3x",
                "target_fps_cap": 60,
                "port17_schedule_mode": "default",
                "graphics_settings": {
                    "render_resolution_px": "2400x1080",
                    "ui_scale": 1.0,
                    "plant_wind_sway": True,
                    "texture_compression_astc": False,
                    "camera_zoom_tier": "middle",
                },
                "warmup_seconds": 30.0,
                "measurement_seconds": 15.0,
                "repeat_index": 1,
                "repeat_count": 3,
                "adb_connection_mode": "usb",
                "adb_version": "1.0.41",
            }
            meta_path = base / "meta_ok.json"
            meta_path.write_text(json.dumps(meta), encoding="utf-8")
            out_json = base / "public" / "trial1.json"

            exp = redact_private_bundle_to_public_report(
                private_bundle_dir=repeat1_bundle,
                metadata_file=meta_path,
                output_path=out_json,
                repo_root=REPO_ROOT,
            )
            self.assertTrue(exp["ok"], msg=f"Export failed: {exp.get('errors')}")
            emitted = json.loads(out_json.read_text(encoding="utf-8"))
            self.assertEqual(emitted["metrics"]["thermal_and_power"]["peak_temp_celsius"], 39.4)
            self.assertEqual(emitted["metrics"]["memory_mib"]["android_pss"], 2000.0)
            self.assertIsNone(emitted["metrics"]["frame_time_ms"]["p50"])
            self.assertIsNone(emitted["metrics"]["frame_time_ms"]["p99"])
            self.assertEqual(emitted["metrics"]["frame_time_ms"]["max"], 25.0)
            self.assertIn("5s-interval PortMobile.Perf frame summary", emitted["variance_and_limitations"]["notes"])

            bad_meta = dict(meta)
            bad_meta["pawn_count"] = 50
            bad_meta_path = base / "meta_mismatch.json"
            bad_meta_path.write_text(json.dumps(bad_meta), encoding="utf-8")
            exp_bad = redact_private_bundle_to_public_report(
                private_bundle_dir=repeat1_bundle,
                metadata_file=bad_meta_path,
                output_path=base / "public" / "rejected.json",
                repo_root=REPO_ROOT,
            )
            self.assertFalse(exp_bad["ok"])
            self.assertFalse((base / "public" / "rejected.json").exists())

    def test_failed_launch_early_exit_and_post_stop_meminfo_are_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            lab_paths = LabPaths(lab_home=base / "lab")
            staged = _stage_verified_lab_apk_and_sdk_tools(lab_paths)
            save_file = base / "ca_lab_fail.rws"
            save_file.write_text(VALID_MINIMAL_RWS_XML, encoding="utf-8")
            base_props = _physical_device_adb_responses("PHYS_FAIL_01")
            policy = SafetyPolicy(authorize_device_writes=True)

            fail_launch_props = dict(base_props)
            fail_launch_props["am start -n"] = CommandResult([], 1, "Error: Activity class does not exist\n", "", 0.01)
            fail_launch_props["dumpsys thermalservice"] = CommandResult([], 0, "Current Status: 0\n", "", 0.01)
            fail_launch_props["dumpsys battery"] = CommandResult(
                [], 0, "  USB powered: true\n  temperature: 300\n", "", 0.01
            )
            adb_launch_fail = SafeAdbClient(
                "adb",
                policy=policy,
                runner=FakeCommandRunner(
                    fail_launch_props,
                    installed_apk_bytes=bytes(staged["apk_bytes"]),  # type: ignore[arg-type]
                    installed_cert_sha256=str(staged["cert_sha256"]),
                ),
            )
            res_launch = run_benchmark_workflow(
                adb_launch_fail,
                lab_paths=lab_paths,
                policy=policy,
                serial="PHYS_FAIL_01",
                scenario_id="ca002-launch-fail",
                scenario_category="normal_operation",
                population_tier=3,
                save_name="ca_lab_fail",
                save_file=save_file,
                repeats=1,
                poll_interval_s=0.05,
                repo_root=REPO_ROOT,
                sleep_fn=lambda _s: None,
            )
            self.assertFalse(res_launch["ok"])
            self.assertEqual(res_launch["status"], "BLOCKED")

            pid_calls = {"n": 0, "running": False}

            def _early_exit_handler(cmd: list[str]) -> CommandResult | None:
                joined = " ".join(cmd)
                if "dumpsys thermalservice" in joined:
                    return CommandResult(cmd, 0, "Current Status: 0\n", "", 0.01)
                if "dumpsys battery" in joined:
                    return CommandResult(cmd, 0, "  USB powered: true\n  temperature: 305\n", "", 0.01)
                if "am start -n" in joined:
                    pid_calls["running"] = True
                    return CommandResult(cmd, 0, "Starting: Intent\n", "", 0.01)
                if "am force-stop" in joined:
                    pid_calls["running"] = False
                    return CommandResult(cmd, 0, "", "", 0.01)
                if "shell pidof" in joined:
                    if not pid_calls["running"]:
                        return CommandResult(cmd, 0, "", "", 0.01)
                    pid_calls["n"] = int(pid_calls["n"]) + 1
                    return CommandResult(cmd, 0, "8801\n" if pid_calls["n"] == 1 else "", "", 0.01)
                return None

            adb_early = SafeAdbClient(
                "adb",
                policy=policy,
                runner=FakeCommandRunner(
                    responses=base_props,
                    handler=_early_exit_handler,
                    installed_apk_bytes=bytes(staged["apk_bytes"]),  # type: ignore[arg-type]
                    installed_cert_sha256=str(staged["cert_sha256"]),
                ),
            )
            res_early = run_benchmark_workflow(
                adb_early,
                lab_paths=lab_paths,
                policy=policy,
                serial="PHYS_FAIL_01",
                scenario_id="ca002-early-exit",
                scenario_category="normal_operation",
                population_tier=3,
                save_name="ca_lab_fail",
                save_file=save_file,
                repeats=1,
                poll_interval_s=0.05,
                repo_root=REPO_ROOT,
                sleep_fn=lambda _s: None,
            )
            self.assertFalse(res_early["ok"])
            self.assertTrue(res_early["trials"][0]["early_exit_detected"])

            aborted_bundle = lab_paths.private_runs_dir / res_early["run_id"] / "repeat_01"
            meta_file = base / "aborted_meta.json"
            meta_file.write_text(
                json.dumps({"report_id": "ca002-aborted-attempt", "verification_status": "LOCAL_VERIFIED"}),
                encoding="utf-8",
            )
            aborted_exp = redact_private_bundle_to_public_report(
                private_bundle_dir=aborted_bundle,
                metadata_file=meta_file,
                output_path=base / "aborted_out.json",
                repo_root=REPO_ROOT,
            )
            self.assertFalse(aborted_exp["ok"])
            self.assertTrue(any("unsuccessful run" in e or "premature process exit" in e for e in aborted_exp["errors"]))

            dead_adb = SafeAdbClient(
                "adb",
                policy=policy,
                runner=FakeCommandRunner({"shell pidof": CommandResult([], 1, "", "", 0.01)}),
            )
            dead_mem = dead_adb.read_meminfo("PHYS_FAIL_01", DEFAULT_TEST_PACKAGE, expected_pid=8801)
            self.assertFalse(dead_mem.captured_while_running)
            self.assertIsNone(dead_mem.android_pss_mib)

    def test_aggregate_steady_state_samples_upper_bound_and_honest_non_pooled_percentiles(self) -> None:
        samples = parse_perf_log_lines(SAMPLE_PERF_LOG_PID_4200, expected_pid=4200)
        self.assertEqual(len(samples), 5)

        agg_multi = aggregate_steady_state_samples(samples, warmup_seconds=30.0, measurement_seconds=15.0)
        self.assertEqual(agg_multi["samples_steady_state"], 3)
        self.assertTrue(agg_multi["continuity_valid"])
        self.assertIsNone(agg_multi["frame_time_ms"]["p50"])
        self.assertIsNone(agg_multi["frame_time_ms"]["p95"])
        self.assertIsNone(agg_multi["frame_time_ms"]["p99"])
        self.assertEqual(agg_multi["frame_time_ms"]["max"], 25.0)
        self.assertEqual(agg_multi["interval_frame_time_summary_ms"]["interval_count"], 3)
        self.assertEqual(agg_multi["interval_frame_time_summary_ms"]["median_of_interval_p50_ms"], 16.6)
        self.assertEqual(agg_multi["interval_frame_time_summary_ms"]["median_of_interval_p99_ms"], 19.2)

        agg_single = aggregate_steady_state_samples(samples[:2], warmup_seconds=30.0, measurement_seconds=10.0)
        self.assertEqual(agg_single["samples_steady_state"], 1)
        self.assertEqual(agg_single["frame_time_ms"]["p50"], 16.6)
        self.assertEqual(agg_single["frame_time_ms"]["p99"], 19.2)
        self.assertEqual(agg_single["frame_time_ms"]["max"], 24.0)

    def test_parse_exit_info_real_android_blocks_pid_scoping_and_unknown_output_fail_closed(self) -> None:
        for unknown_out in (
            "",
            "Unknown command: exit-info\n",
            "Random OEM garbage without blocks\n",
            "ApplicationExitInfo #0: foo=bar\n",
            "ApplicationExitInfo #0: reason=TOTALLY_MADE_UP_REASON\n",
        ):
            res = parse_exit_info(unknown_out, DEFAULT_TEST_PACKAGE)
            self.assertFalse(res.verified, msg=f"Should fail closed for {unknown_out!r}")
            self.assertIsNone(res.crash_count)
            self.assertIsNone(res.anr_count)

        aosp_dump = (
            f"Activity manager exit info:\n"
            f"  ApplicationExitInfo #0:\n"
            f"    timestamp=2026-12-24 14:22:10.123 pid=6200 realUid=10311\n"
            f"    process={DEFAULT_TEST_PACKAGE} reason=10 (USER REQUESTED) subreason=0 status=0\n"
            f"  ApplicationExitInfo #1:\n"
            f"    timestamp=2026-12-23 08:10:00.000 pid=5100 realUid=10311\n"
            f"    process={DEFAULT_TEST_PACKAGE} reason=5 (CRASH NATIVE) subreason=0 status=11\n"
        )
        clean_6200 = parse_exit_info(
            aosp_dump, DEFAULT_TEST_PACKAGE, target_pid=6200, since_timestamp="2026-12-24 14:00:00.000"
        )
        self.assertTrue(clean_6200.verified)
        self.assertEqual(clean_6200.crash_count, 0)
        self.assertEqual(clean_6200.anr_count, 0)

        crash_5100 = parse_exit_info(aosp_dump, DEFAULT_TEST_PACKAGE, target_pid=5100)
        self.assertTrue(crash_5100.verified)
        self.assertEqual(crash_5100.crash_count, 1)
        self.assertEqual(crash_5100.native_crash_count, 1)

        unmatched = parse_exit_info(aosp_dump, DEFAULT_TEST_PACKAGE, target_pid=9999)
        self.assertFalse(unmatched.verified)
        self.assertIsNone(unmatched.crash_count)

    def test_redactor_rejects_missing_ram_fake_fallbacks_unbacked_metadata_and_aborted_exports(self) -> None:
        synthetic_tok = "gh" + "p_" + ("a1b2c3d4" * 5)
        raw_sensitive = (
            r"Path C:\Users\alice\RimWorld\MyColony.rws serial=ZX998877 "
            f"ip=192.168.1.42 mac=AA:BB:CC:DD:EE:FF token={synthetic_tok} "
            "steam=76561198012345678"
        )
        redacted = redact_text(raw_sensitive, serials=["ZX998877"])
        for leak in (
            "alice",
            "ZX998877",
            "192.168.1.42",
            "AA:BB:CC:DD:EE:FF",
            synthetic_tok[:8],
            "76561198012345678",
            "MyColony.rws",
        ):
            self.assertNotIn(leak, redacted)

        missing_ram_device = DeviceProfile(
            serial_redacted=redact_serial("DEV_NORAM"),
            state="device",
            model="Pixel-Test",
            manufacturer="OEM",
            soc="SM8650",
            cpu_abi="arm64-v8a",
            supported_abis=["arm64-v8a"],
            android_version="14",
            sdk_int=34,
            ram_mib=None,
            storage_free_mib=50000,
            gpu_model="Adreno 750",
            gpu_driver_version="744.0",
            vulkan_api_version="1.3.0",
            arm64_compatible=True,
            sdk_compatible=True,
            mali_g720_risk_detected=False,
            is_physical_device=True,
        )
        perf_summary = aggregate_steady_state_samples(
            parse_perf_log_lines(SAMPLE_PERF_LOG_PID_4200, expected_pid=4200),
            warmup_seconds=30.0,
            measurement_seconds=15.0,
        )
        with self.assertRaises(ValueError):
            build_baseline_benchmark_report(
                report_id="ca002-reject-no-ram",
                device=missing_ram_device,
                package_id=DEFAULT_TEST_PACKAGE,
                artifact_sha256="sha256:" + ("a" * 64),
                upstream_commit="31b10332317715a8a833607f5035fece81f84f32",
                ca_commit="89f768be7e9a68e360fa066245ff0734d3d0fcfb",
                rimworld_version="1.7.5028",
                dotnet_runtime_version="10.0.12",
                active_dlcs=[],
                active_mods=[],
                scenario_id="ca002-normal-10p",
                scenario_category="normal_operation",
                population_tier=10,
                pawn_count=10,
                animal_count=0,
                map_size="250x250",
                save_id_hash="sha256:" + ("b" * 64),
                simulation_speed="3x",
                target_fps_cap=60,
                port17_schedule_mode="default",
                graphics_settings={
                    "render_resolution_px": "2400x1080",
                    "ui_scale": 1.0,
                    "plant_wind_sway": True,
                    "texture_compression_astc": False,
                    "camera_zoom_tier": "middle",
                },
                warmup_seconds=30.0,
                measurement_seconds=15.0,
                repeat_index=1,
                repeat_count=1,
                adb_connection_mode="usb",
                adb_version="1.0.41",
                raw_log_bundle_sha256="sha256:" + ("e" * 64),
                perf_summary=perf_summary,
                meminfo=MeminfoSnapshot(2000.0, 500.0, 256.0, 2500.0, captured_while_running=True, captured_pid=4200),
                thermal_start=ThermalSnapshot(0, 30.5, True, 4000000),
                thermal_end=ThermalSnapshot(0, 34.0, True, 4000000),
                gfxinfo_probe=GfxinfoProbeResult(False, 0, "Empty Vulkan PROFILEDATA.", captured_while_running=True),
                exit_info=ExitInfoResult(0, 0, 0, verified=True, matched_pid=4200, matched_entries=1),
            )

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            unbacked = root / "unbacked_bundle"
            unbacked.mkdir()
            (unbacked / "logcat_port17.txt").write_text(SAMPLE_PERF_LOG_PID_4200, encoding="utf-8")
            meta_f = root / "meta.json"
            meta_f.write_text("{}", encoding="utf-8")
            unbacked_res = redact_private_bundle_to_public_report(
                private_bundle_dir=unbacked,
                metadata_file=meta_f,
                output_path=root / "out.json",
                repo_root=REPO_ROOT,
            )
            self.assertFalse(unbacked_res["ok"])
            self.assertIn("captured_evidence.json", unbacked_res["errors"][0])


class TestDryRunCliAndIntegrityChecks(unittest.TestCase):
    """Integrity, Mali-G720 risk detection, builder key-creation guard, and CLI dry-run checks."""

    def test_verify_rimworld_installation_and_port17_checkout_missing_policy(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            harmony = _write_valid_harmony_304_dll(base / "0Harmony.dll")

            unverified_zip = base / "RimWorld_1.7.5028_rev893.zip"
            unverified_zip.write_bytes(b"PK\x03\x04unverified")
            res_zip = verify_rimworld_installation(unverified_zip, harmony, repo_root=REPO_ROOT, provenance_attested=True)
            self.assertFalse(res_zip["ok"])
            self.assertTrue(any("never extracts, imports, or executes unverified game archives" in e for e in res_zip["errors"]))

            rw16 = _populate_valid_rimworld_5028_dir(base / "rw16", version_line="1.6.4400 rev100\n")
            res16 = verify_rimworld_installation(rw16, harmony, repo_root=REPO_ROOT, provenance_attested=True)
            self.assertFalse(res16["ok"])
            self.assertEqual(res16["status"], "LOCAL_REQUIRED")

            rw_old17 = _populate_valid_rimworld_5028_dir(base / "rw4998", version_line="1.7.4998 rev312\n")
            (rw_old17 / WINDOWING_ASSEMBLY_NAME).unlink()
            res_old17 = verify_rimworld_installation(rw_old17, harmony, repo_root=REPO_ROOT, provenance_attested=True)
            self.assertFalse(res_old17["ok"])
            self.assertTrue(any("Waylith.Windowing.dll" in e for e in res_old17["errors"]))

            rw5028 = _populate_valid_rimworld_5028_dir(base / "rw5028")
            res5028 = verify_rimworld_installation(rw5028, harmony, repo_root=REPO_ROOT, provenance_attested=True)
            self.assertTrue(res5028["ok"], msg=f"Unexpected errors: {res5028['errors']}")
            self.assertEqual(res5028["detected_version"], "1.7.5028")
            self.assertEqual(res5028["detected_version_full"], "1.7.5028 rev893")
            self.assertIn("Waylith.Windowing.dll", res5028["input_digests"])

            missing_p17 = verify_port17_checkout(base / "nonexistent-port17", repo_root=REPO_ROOT)
            self.assertFalse(missing_p17["ok"])
            self.assertEqual(missing_p17["status"], "LOCAL_REQUIRED")
            self.assertFalse(missing_p17["official_evidence_eligible"])

    def test_mali_g720_risk_flag_and_builder_refuses_automatic_key_creation(self) -> None:
        mali_props = _physical_device_adb_responses("MALI_DEV_01")
        mali_props["getprop ro.soc.model"] = CommandResult([], 0, "MT6989\n", "", 0.01)
        mali_props["dumpsys SurfaceFlinger"] = CommandResult(
            [], 0, "GLES: ARM, Mali-G720-Immortalis MC12, OpenGL ES 3.2 v1.r47p0\n", "", 0.01
        )
        profile = SafeAdbClient("adb", runner=FakeCommandRunner(mali_props)).discover_device_profile("MALI_DEV_01")
        self.assertTrue(profile.is_physical_device)
        self.assertTrue(profile.mali_g720_risk_detected)
        self.assertEqual(profile.vulkan_api_version, "1.3.0")

        with tempfile.TemporaryDirectory() as tmp:
            lab_paths = LabPaths(lab_home=Path(tmp) / "lab")
            policy = SafetyPolicy(authorize_key_creation=False)
            b_dry = build_port17_test_apk(
                lab_paths=lab_paths, policy=policy, rimworld_dir=None, harmony_dll=None, repo_root=REPO_ROOT, dry_run=True
            )
            self.assertTrue(b_dry["ok"])
            self.assertEqual(len(b_dry["planned_steps"]), 10)
            self.assertEqual(b_dry["planned_steps"][3]["step"], "windowing")
            self.assertEqual(b_dry["modprep_rules_version"], 16)

            b_live = build_port17_test_apk(
                lab_paths=lab_paths, policy=policy, rimworld_dir=None, harmony_dll=None, repo_root=REPO_ROOT, dry_run=False
            )
            self.assertFalse(b_live["ok"])
            self.assertTrue(any("authorize-key-creation" in blk for blk in b_live["blockers"]))

            self.assertTrue(stage_smoke_test_mod(lab_paths=lab_paths, rimworld_dir=None, repo_root=REPO_ROOT, dry_run=True)["ok"])
            self.assertTrue(cleanup_temporary_device_state(None, serial=None, policy=policy, dry_run=True)["ok"])

    def test_cli_dry_run_commands_and_refusal_exit_codes(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            lab_home = str(Path(tmp) / "cli_lab")
            with contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(cli_main(["--lab-home", lab_home, "preflight", "--public-safe", "--json"]), 0)
                self.assertEqual(cli_main(["--lab-home", lab_home, "build", "--dry-run", "--json"]), 0)
                self.assertEqual(cli_main(["--lab-home", lab_home, "stage-smoke-mod", "--dry-run", "--json"]), 0)
                self.assertEqual(cli_main(["--lab-home", lab_home, "smoke", "--dry-run", "--json"]), 0)
                self.assertEqual(cli_main(["--lab-home", lab_home, "benchmark", "--dry-run", "--json"]), 0)
                self.assertEqual(cli_main(["--lab-home", lab_home, "cleanup", "--dry-run", "--json"]), 0)
                self.assertEqual(
                    cli_main(["--lab-home", lab_home, "build", "--dry-run", "--test-package", "com.local.waylith.port"]),
                    2,
                )
                self.assertEqual(
                    cli_main(["--lab-home", lab_home, "build", "--dry-run", "--test-package", "com.example.other"]),
                    2,
                )
                self.assertEqual(
                    cli_main(["--lab-home", lab_home, "benchmark", "--dry-run", "--max-run-temp", "49.0"]),
                    2,
                )
                self.assertEqual(
                    cli_main(["--lab-home", lab_home, "benchmark", "--dry-run", "--save-name", "PersonalColony"]),
                    2,
                )

        with self.assertRaises(ValueError):
            validate_lab_save_name("MyColony")
        self.assertEqual(validate_lab_save_name("ca_lab_tier10"), "ca_lab_tier10")
        self.assertIn("frameRate=60", format_mobile_settings_config(target_fps_cap=60, port17_schedule_mode="default"))
        self.assertIn("load ca_lab_tier10", format_perftest_config(save_name="ca_lab_tier10", speed=3))
        with self.assertRaises(ValueError):
            AgentRpcClient(host="0.0.0.0", port=18765, token=generate_ephemeral_token())
        with self.assertRaises(ValueError):
            format_agent_switch_file(18765, "short")
        self.assertEqual(len(parse_adb_devices("List of devices attached\nSER1 device model:Test\n")), 1)
        self.assertFalse(parse_gfxinfo_framestats_probe("---PROFILEDATA---\nFlags,A,B\n---PROFILEDATA---\n").supported)
        self.assertEqual(
            parse_meminfo("  Native Heap   512000\n  Graphics   262144\nTOTAL PSS:   2048000   TOTAL RSS:   2560000\n").android_pss_mib,
            2000.0,
        )
        th = ThermalHistory()
        th.record(ThermalSnapshot(0, 31.0, True, None))
        th.record(ThermalSnapshot(1, 38.5, True, None))
        th.record(ThermalSnapshot(0, 35.0, True, None))
        self.assertEqual(th.peak_temp_celsius, 38.5)
        self.assertEqual(th.max_thermal_status, 1)
        self.assertEqual(len(parse_scene_set_events(SAMPLE_PERF_LOG_PID_4200, expected_pid=4200)), 1)
        self.assertEqual(parse_startup_ms(SAMPLE_PERF_LOG_PID_4200, expected_pid=4200), 14800.0)


# ==============================================================================
# CA-002-R2 Focused Regression Test Suites (Findings #1 .. #5)
# ==============================================================================


class TestCa002R2RealApkSetupAndKeystoreBinding(unittest.TestCase):
    """CA-002-R2 Finding #1: Mandatory apksigner/aapt2, explicit serial, installed APK verification, keystore binding, and PortSetup gate."""

    def test_live_install_and_workflows_require_apksigner_aapt2_and_explicit_serial(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            lab_paths = LabPaths(lab_home=base / "lab")
            staged = _stage_verified_lab_apk_and_sdk_tools(lab_paths)
            apk_file = staged["apk_path"]
            assert isinstance(apk_file, Path)
            save_file = base / "ca_lab_seed.rws"
            save_file.write_text(VALID_MINIMAL_RWS_XML, encoding="utf-8")

            policy = SafetyPolicy(authorize_device_writes=True)
            base_props = _physical_device_adb_responses("PHYS_ONLY_01")

            # 1. `install_test_apk` requires both apksigner and aapt2 by default (structural-only is rejected)
            no_tools_runner = FakeCommandRunner(base_props)
            no_tools_adb = SafeAdbClient("adb", policy=policy, runner=no_tools_runner)
            with self.assertRaises(PermissionError):
                no_tools_adb.install_test_apk(
                    "PHYS_ONLY_01",
                    apk_file,
                    DEFAULT_TEST_PACKAGE,
                    build_manifest_path=staged["manifest_path"],  # type: ignore[arg-type]
                )
            self.assertEqual(sum(1 for c in no_tools_runner.calls if "install" in c), 0)

            # 2. Live smoke and benchmark require explicit `--serial` even when a single device is attached
            single_dev_adb = SafeAdbClient(
                "adb",
                policy=policy,
                runner=FakeCommandRunner(
                    base_props,
                    installed_apk_bytes=bytes(staged["apk_bytes"]),  # type: ignore[arg-type]
                    installed_cert_sha256=str(staged["cert_sha256"]),
                ),
            )
            smoke_no_serial = run_smoke_workflow(
                single_dev_adb,
                lab_paths=lab_paths,
                policy=policy,
                serial=None,
                seed_save_file=save_file,
                repo_root=REPO_ROOT,
            )
            self.assertFalse(smoke_no_serial["ok"])
            self.assertEqual(smoke_no_serial["status"], "BLOCKED")
            self.assertIn("explicit --serial", smoke_no_serial["blockers"][0])

            bench_no_serial = run_benchmark_workflow(
                single_dev_adb,
                lab_paths=lab_paths,
                policy=policy,
                serial=None,
                scenario_id="ca002-no-serial",
                scenario_category="normal_operation",
                population_tier=10,
                save_name="ca_lab_tier10",
                save_file=save_file,
                repo_root=REPO_ROOT,
            )
            self.assertFalse(bench_no_serial["ok"])
            self.assertEqual(bench_no_serial["status"], "BLOCKED")
            self.assertIn("explicit --serial", bench_no_serial["blockers"][0])

            # 3. Omitting `--apk` still pulls and cryptographically verifies the installed on-device APK,
            #    rejecting a re-signed / modified installed APK before any push or launch!
            tampered_apk_bytes, tampered_cert = _build_synthetic_apk_bytes(
                DEFAULT_TEST_PACKAGE, signed_v2_cert_seed=b"tampered-on-device-signer"
            )
            tampered_runner = FakeCommandRunner(
                {
                    **base_props,
                    "dumpsys thermalservice": CommandResult([], 0, "Current Status: 0\n", "", 0.01),
                    "dumpsys battery": CommandResult([], 0, "  USB powered: true\n  temperature: 300\n", "", 0.01),
                },
                installed_apk_bytes=tampered_apk_bytes,
                installed_cert_sha256=tampered_cert,
            )
            tampered_adb = SafeAdbClient("adb", policy=policy, runner=tampered_runner)
            smoke_tampered = run_smoke_workflow(
                tampered_adb,
                lab_paths=lab_paths,
                policy=policy,
                serial="PHYS_ONLY_01",
                apk_path=None,  # `--apk` intentionally omitted!
                seed_save_file=save_file,
                repo_root=REPO_ROOT,
            )
            self.assertFalse(smoke_tampered["ok"])
            self.assertEqual(smoke_tampered["status"], "BLOCKED")
            self.assertEqual(smoke_tampered["substeps"]["apk_verification_and_install"]["status"], "BLOCKED")
            self.assertEqual(sum(1 for c in tampered_runner.calls if "push" in c or "start" in c), 0)

    def test_builder_binds_dedicated_lab_keystore_refuses_upstream_keystore_and_clears_stale_manifest_on_failure(self) -> None:
        # Confirm build step graph never invokes host/stage.sh device/root/chown modes
        for step_name, argv, env_ov in PORT17_BUILD_STEPS:
            if "host/stage.sh" in " ".join(argv):
                self.assertEqual(argv, ["bash", "host/stage.sh", "build"])
            if step_name == "apk":
                self.assertEqual(env_ov.get("PAYLOAD"), "port")

        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            lab_paths = LabPaths(lab_home=base / "lab")
            staged = _stage_verified_lab_apk_and_sdk_tools(lab_paths, cert_seed=b"dedicated-calab-keystore-v1")
            expected_cert_sha = str(staged["cert_sha256"])

            # Populate verified RimWorld 1.7.5028 rev893 + Harmony 3.0.4 + clean pinned Port17 stub checkout
            rw_dir = _populate_valid_rimworld_5028_dir(base / "rw5028")
            harmony = _write_valid_harmony_304_dll(base / "0Harmony.dll")
            fake_bash = base / "bash.exe"
            fake_bash.write_text("stub", encoding="utf-8")

            lock = load_port17_lock(REPO_ROOT)
            lab_paths.upstream_port17.mkdir(parents=True, exist_ok=True)
            # Copy actual verified upstream files from external checkout if present, or mock verify_port17_checkout
            policy = SafetyPolicy(authorize_key_creation=True)

            # 1. Pre-existing `upstream/port17/port17.keystore` MUST block immediately AND clear any stale manifest
            upstream_ks = lab_paths.upstream_port17 / "port17.keystore"
            upstream_ks.write_bytes(b"preexisting-upstream-ks")
            self.assertTrue(Path(staged["manifest_path"]).is_file())  # type: ignore[arg-type]

            res_pre_ks = build_port17_test_apk(
                lab_paths=lab_paths,
                policy=policy,
                rimworld_dir=rw_dir,
                harmony_dll=harmony,
                provenance_attested=True,
                bash_binary=str(fake_bash),
                repo_root=REPO_ROOT,
                dry_run=False,
            )
            self.assertFalse(res_pre_ks["ok"])
            self.assertEqual(res_pre_ks["status"], "BLOCKED")
            self.assertIn("port17.keystore", res_pre_ks["blockers"][0])
            # Stale manifest and staged APK were cleared!
            self.assertFalse(Path(staged["manifest_path"]).exists())  # type: ignore[arg-type]
            self.assertFalse(Path(staged["apk_path"]).exists())  # type: ignore[arg-type]
            upstream_ks.unlink()

            # 2. Build output signed by a DIFFERENT certificate than `calab.keystore` MUST fail closed (zero self-attestation!)
            lab_paths.keystore_path.write_bytes(b"dedicated-calab-jks")
            wrong_apk_bytes, wrong_cert_sha = _build_synthetic_apk_bytes(
                DEFAULT_TEST_PACKAGE, signed_v2_cert_seed=b"unexpected-rogue-build-key"
            )
            assert wrong_cert_sha is not None and wrong_cert_sha != expected_cert_sha

            def _rogue_build_handler(cmd: list[str]) -> CommandResult | None:
                joined = " ".join(cmd)
                if "-list" in cmd and "-keystore" in cmd:
                    # Keytool reports dedicated calab.keystore fingerprint (`expected_cert_sha`)
                    self.assertNotIn("secret-ks-pass", joined)
                    self.assertIn("-storepass:env", cmd)
                    return CommandResult(cmd, 0, _format_keytool_sha256(expected_cert_sha), "", 0.01)
                if cmd[-1] == "host/build.sh":
                    out_apk = lab_paths.upstream_port17 / "build" / "port17-tester-test.apk"
                    out_apk.parent.mkdir(parents=True, exist_ok=True)
                    out_apk.write_bytes(wrong_apk_bytes)
                    return CommandResult(cmd, 0, "built\n", "", 0.05)
                if "dump" in cmd and "badging" in cmd:
                    return CommandResult(cmd, 0, f"package: name='{DEFAULT_TEST_PACKAGE}'\n", "", 0.01)
                if "verify" in cmd and "--print-certs" in cmd:
                    raw_wrong = wrong_cert_sha.split(":", 1)[1]
                    return CommandResult(cmd, 0, f"Signer #1 certificate SHA-256 digest: {raw_wrong}\n", "", 0.01)
                return None

            ok_p17_stub = {
                "ok": True,
                "status": "LOCAL_VERIFIED",
                "official_evidence_eligible": True,
                "pinned_commit_sha": lock["pinned_commit_sha"],
                "actual_commit_sha": lock["pinned_commit_sha"],
                "errors": [],
                "warnings": [],
            }
            with (
                mock.patch("tools.device_lab.builder.verify_port17_checkout", return_value=ok_p17_stub),
                mock.patch.dict(os.environ, {"PORT17_KS_PASS": "secret-ks-pass"}),
            ):
                res_mismatch = build_port17_test_apk(
                    lab_paths=lab_paths,
                    policy=policy,
                    rimworld_dir=rw_dir,
                    harmony_dll=harmony,
                    provenance_attested=True,
                    bash_binary=str(fake_bash),
                    repo_root=REPO_ROOT,
                    dry_run=False,
                    runner=FakeCommandRunner(handler=_rogue_build_handler),
                )
            self.assertFalse(res_mismatch["ok"])
            self.assertEqual(res_mismatch["status"], "BLOCKED")
            self.assertFalse(lab_paths.build_manifest_path(DEFAULT_TEST_PACKAGE).exists())
            self.assertFalse(lab_paths.staged_apk_path(DEFAULT_TEST_PACKAGE).exists())
            self.assertFalse(upstream_ks.exists())

            # 3. Matching keystore-signed APK passes verification and writes keystore-bound build manifest
            good_apk_bytes = bytes(staged["apk_bytes"])  # type: ignore[arg-type]

            def _good_build_handler(cmd: list[str]) -> CommandResult | None:
                if "-list" in cmd and "-keystore" in cmd:
                    return CommandResult(cmd, 0, _format_keytool_sha256(expected_cert_sha), "", 0.01)
                if cmd[-1] == "host/build.sh":
                    out_apk = lab_paths.upstream_port17 / "build" / "port17-tester-test.apk"
                    out_apk.parent.mkdir(parents=True, exist_ok=True)
                    out_apk.write_bytes(good_apk_bytes)
                    return CommandResult(cmd, 0, "built\n", "", 0.05)
                if "dump" in cmd and "badging" in cmd:
                    return CommandResult(cmd, 0, f"package: name='{DEFAULT_TEST_PACKAGE}'\n", "", 0.01)
                if "verify" in cmd and "--print-certs" in cmd:
                    raw_ok = expected_cert_sha.split(":", 1)[1]
                    return CommandResult(cmd, 0, f"Signer #1 certificate SHA-256 digest: {raw_ok}\n", "", 0.01)
                return None

            with (
                mock.patch("tools.device_lab.builder.verify_port17_checkout", return_value=ok_p17_stub),
                mock.patch.dict(os.environ, {"PORT17_KS_PASS": "secret-ks-pass"}),
            ):
                res_good = build_port17_test_apk(
                    lab_paths=lab_paths,
                    policy=policy,
                    rimworld_dir=rw_dir,
                    harmony_dll=harmony,
                    provenance_attested=True,
                    bash_binary=str(fake_bash),
                    repo_root=REPO_ROOT,
                    dry_run=False,
                    runner=FakeCommandRunner(handler=_good_build_handler),
                )
            self.assertTrue(res_good["ok"], msg=f"Unexpected build blockers: {res_good.get('blockers')}")
            self.assertEqual(res_good["signing_cert_sha256"], expected_cert_sha)
            self.assertTrue(lab_paths.build_manifest_path(DEFAULT_TEST_PACKAGE).is_file())
            self.assertFalse(upstream_ks.exists())

    def test_unimported_on_device_game_setup_blocks_before_any_prelaunch_config_writes(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            lab_paths = LabPaths(lab_home=base / "lab")
            staged = _stage_verified_lab_apk_and_sdk_tools(lab_paths)
            save_file = base / "ca_lab_seed.rws"
            save_file.write_text(VALID_MINIMAL_RWS_XML, encoding="utf-8")
            policy = SafetyPolicy(authorize_device_writes=True)
            base_props = {
                **_physical_device_adb_responses("PHYS_SETUP_01"),
                "dumpsys thermalservice": CommandResult([], 0, "Current Status: 0\n", "", 0.01),
                "dumpsys battery": CommandResult([], 0, "  USB powered: true\n  temperature: 302\n", "", 0.01),
            }

            # Case A: `PAYLOAD=port` freshly installed -> `remote_fs` is empty (zero game files imported yet)
            empty_fs_runner = FakeCommandRunner(
                base_props,
                remote_fs={},
                installed_apk_bytes=bytes(staged["apk_bytes"]),  # type: ignore[arg-type]
                installed_cert_sha256=str(staged["cert_sha256"]),
            )
            adb_empty_setup = SafeAdbClient("adb", policy=policy, runner=empty_fs_runner)
            smoke_unimported = run_smoke_workflow(
                adb_empty_setup,
                lab_paths=lab_paths,
                policy=policy,
                serial="PHYS_SETUP_01",
                seed_save_file=save_file,
                repo_root=REPO_ROOT,
            )
            self.assertFalse(smoke_unimported["ok"])
            self.assertEqual(smoke_unimported["status"], "LOCAL_REQUIRED")
            self.assertEqual(smoke_unimported["substeps"]["imported_game_setup_gate"]["status"], "LOCAL_REQUIRED")
            self.assertEqual(sum(1 for c in empty_fs_runner.calls if "push" in c or "start" in c), 0)

            # Case B: Wrong imported RimWorld version (`1.7.4998 rev312` instead of `1.7.5028 rev893`)
            old_ver_runner = FakeCommandRunner(
                base_props,
                remote_fs=_default_imported_remote_fs(rimworld_version_full="1.7.4998 rev312"),
                installed_apk_bytes=bytes(staged["apk_bytes"]),  # type: ignore[arg-type]
                installed_cert_sha256=str(staged["cert_sha256"]),
            )
            adb_old_ver = SafeAdbClient("adb", policy=policy, runner=old_ver_runner)
            bench_old_ver = run_benchmark_workflow(
                adb_old_ver,
                lab_paths=lab_paths,
                policy=policy,
                serial="PHYS_SETUP_01",
                scenario_id="ca002-old-import",
                scenario_category="normal_operation",
                population_tier=10,
                save_name="ca_lab_tier10",
                save_file=save_file,
                repo_root=REPO_ROOT,
            )
            self.assertFalse(bench_old_ver["ok"])
            self.assertEqual(bench_old_ver["status"], "LOCAL_REQUIRED")
            self.assertTrue(any("1.7.4998 rev312" in b for b in bench_old_ver["blockers"]))
            self.assertEqual(sum(1 for c in old_ver_runner.calls if "push" in c or "start" in c), 0)


class TestCa002R2NumericPolicyGuardsAndMutationOwnership(unittest.TestCase):
    """CA-002-R2 Finding #2: Reject NaN/Inf/bool policy bypasses, check I/O errors vs absence, preserve pre-existing artifacts, and retain backups on failed restore."""

    def test_safety_policy_thermal_snapshot_and_cli_reject_nan_infinity_booleans_and_invalid_types(self) -> None:
        bad_floats: tuple[object, ...] = (float("nan"), float("inf"), float("-inf"), True, False, "34.0", None)
        for bad_val in bad_floats:
            with self.assertRaises(ValueError, msg=f"max_start_temp_c accepted {bad_val!r}"):
                SafetyPolicy(max_start_temp_c=bad_val)  # type: ignore[arg-type]
            with self.assertRaises(ValueError, msg=f"max_run_temp_c accepted {bad_val!r}"):
                SafetyPolicy(max_run_temp_c=bad_val)  # type: ignore[arg-type]
            with self.assertRaises(ValueError, msg=f"command_timeout_s accepted {bad_val!r}"):
                SafetyPolicy(command_timeout_s=bad_val)  # type: ignore[arg-type]

        for non_bool in (1, 0, "true", None):
            with self.assertRaises(ValueError):
                SafetyPolicy(authorize_device_writes=non_bool)  # type: ignore[arg-type]

        for bad_int in (True, False, 2.5, "3", -1, 4):
            with self.assertRaises(ValueError, msg=f"severe_thermal_status accepted {bad_int!r}"):
                SafetyPolicy(severe_thermal_status=bad_int)  # type: ignore[arg-type]

        policy = SafetyPolicy()
        for nonfinite_temp in (float("nan"), float("inf"), float("-inf"), True):
            snap = ThermalSnapshot(0, nonfinite_temp, True, None)  # type: ignore[arg-type]
            self.assertFalse(snap.monitoring_valid()[0])
            self.assertTrue(snap.is_unsafe(policy)[0])
            self.assertTrue(snap.exceeds_start_envelope(policy)[0])

        with tempfile.TemporaryDirectory() as tmp:
            lab_home = str(Path(tmp) / "nan_cli_lab")
            for bad_cli in (
                ["--lab-home", lab_home, "benchmark", "--dry-run", "--max-run-temp", "nan"],
                ["--lab-home", lab_home, "benchmark", "--dry-run", "--max-start-temp", "inf"],
                ["--lab-home", lab_home, "benchmark", "--dry-run", "--warmup=-inf"],
                ["--lab-home", lab_home, "benchmark", "--dry-run", "--duration", "NaN"],
            ):
                with contextlib.redirect_stderr(io.StringIO()):
                    self.assertEqual(cli_main(bad_cli), 2)

    def test_owned_mutation_scope_preserves_preexisting_lab_artifacts_distinguishes_io_errors_and_retains_backup_on_failed_restore(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            backups_dir = base / "backups"
            scratch = base / "scratch"
            scratch.mkdir()
            policy = SafetyPolicy(authorize_device_writes=True)
            remote_base = f"/storage/emulated/0/Android/data/{DEFAULT_TEST_PACKAGE}/files"

            # 1. `ensure_stopped` fails closed if `am force-stop` returns non-zero
            stop_fail_adb = SafeAdbClient(
                "adb",
                policy=policy,
                runner=FakeCommandRunner({"am force-stop": CommandResult([], 1, "", "device offline", 0.01)}),
            )
            scope_stop_fail = OwnedDeviceMutationScope(
                stop_fail_adb, serial="SER1", package_id=DEFAULT_TEST_PACKAGE, backups_dir=backups_dir
            )
            with self.assertRaises(RuntimeError):
                scope_stop_fail.ensure_stopped(timeout_s=0.5, sleep_fn=lambda _s: None)

            # 2. `probe_remote_path_state` raises on ADB I/O failure (exit 255) instead of assuming absence!
            io_fail_runner = FakeCommandRunner(
                {"CA_STATE:FILE": CommandResult([], 255, "", "adb: device transport lost", 0.01)}
            )
            io_fail_adb = SafeAdbClient("adb", policy=policy, runner=io_fail_runner)
            scope_io_fail = OwnedDeviceMutationScope(
                io_fail_adb, serial="SER1", package_id=DEFAULT_TEST_PACKAGE, backups_dir=backups_dir
            )
            with self.assertRaises(RuntimeError):
                scope_io_fail.stage_text_file(
                    "game/mobile.txt", "frameRate=60\n", scratch_dir=scratch, local_name="mobile.txt"
                )
            self.assertEqual(sum(1 for c in io_fail_runner.calls if "push" in c or "rm" in c), 0)

            # 3. Pre-existing files are backed up and restored byte-for-byte; save collisions are refused; untouched files survive!
            pre_fs = _default_imported_remote_fs()
            prior_save_key = f"{remote_base}/{RIMWORLD_DATA_REL}/Saves/ca_lab_prior_fixture.rws"
            untouched_save_key = f"{remote_base}/{RIMWORLD_DATA_REL}/Saves/ca_lab_untouched_user.rws"
            prior_mc_key = f"{remote_base}/{RIMWORLD_DATA_REL}/Config/ModsConfig.xml"
            prior_mobile_key = f"{remote_base}/game/mobile.txt"
            prior_mod_dll_key = f"{remote_base}/game/Mods/ColonyAutonomy.SmokeTest/1.7/Assemblies/ColonyAutonomy.SmokeTest.dll"

            pre_fs[prior_save_key] = b"<savegame>PRIOR_FIXTURE</savegame>"
            pre_fs[untouched_save_key] = b"<savegame>UNTOUCHED</savegame>"
            pre_fs[prior_mc_key] = b"<ModsConfigData><version>PRIOR_USER_MC</version></ModsConfigData>"
            pre_fs[prior_mobile_key] = b"frameRate=120\nschedule=1\n"
            pre_fs[prior_mod_dll_key] = b"MZ-prior-mod-dll"

            fs_runner = FakeCommandRunner(remote_fs=pre_fs)
            adb = SafeAdbClient("adb", policy=policy, runner=fs_runner)
            scope = OwnedDeviceMutationScope(
                adb, serial="SER1", package_id=DEFAULT_TEST_PACKAGE, backups_dir=backups_dir
            )

            # Save collision with `allow_backup_overwrite=False` MUST refuse without modifying or deleting `prior_save_key`!
            new_save = scratch / "new.rws"
            new_save.write_text(VALID_MINIMAL_RWS_XML, encoding="utf-8")
            with self.assertRaises(RuntimeError):
                scope.stage_local_file(
                    f"{RIMWORLD_DATA_REL}/Saves/ca_lab_prior_fixture.rws",
                    new_save,
                    allow_backup_overwrite=False,
                )
            self.assertEqual(fs_runner.remote_fs[prior_save_key], b"<savegame>PRIOR_FIXTURE</savegame>")

            # Overwrite `ModsConfig.xml` and `mobile.txt`, quarantine `ColonyAutonomy.SmokeTest.dll`, and stage a brand-new save
            scope.stage_text_file(
                f"{RIMWORLD_DATA_REL}/Config/ModsConfig.xml",
                "<ModsConfigData><version>TEMP_RUN</version></ModsConfigData>",
                scratch_dir=scratch,
                local_name="ModsConfig.xml",
            )
            scope.stage_text_file("game/mobile.txt", "frameRate=60\n", scratch_dir=scratch, local_name="mobile.txt")
            scope.temporarily_absent_file(
                "game/Mods/ColonyAutonomy.SmokeTest/1.7/Assemblies/ColonyAutonomy.SmokeTest.dll"
            )
            scope.stage_local_file(
                f"{RIMWORLD_DATA_REL}/Saves/ca_lab_created_this_run.rws",
                new_save,
                allow_backup_overwrite=False,
            )

            self.assertNotIn(prior_mod_dll_key, fs_runner.remote_fs)
            self.assertIn(f"{remote_base}/{RIMWORLD_DATA_REL}/Saves/ca_lab_created_this_run.rws", fs_runner.remote_fs)

            td = scope.teardown()
            self.assertTrue(td["ok"], msg=f"Unexpected teardown errors: {td['errors']}")
            self.assertEqual(fs_runner.remote_fs[prior_save_key], b"<savegame>PRIOR_FIXTURE</savegame>")
            self.assertEqual(fs_runner.remote_fs[untouched_save_key], b"<savegame>UNTOUCHED</savegame>")
            self.assertEqual(
                fs_runner.remote_fs[prior_mc_key],
                b"<ModsConfigData><version>PRIOR_USER_MC</version></ModsConfigData>",
            )
            self.assertEqual(fs_runner.remote_fs[prior_mobile_key], b"frameRate=120\nschedule=1\n")
            self.assertEqual(fs_runner.remote_fs[prior_mod_dll_key], b"MZ-prior-mod-dll")
            self.assertNotIn(
                f"{remote_base}/{RIMWORLD_DATA_REL}/Saves/ca_lab_created_this_run.rws",
                fs_runner.remote_fs,
            )

            # 4. Failed restore MUST retain local `.bak` file on disk and report `retained_backups`!
            fail_restore_state = {"fail_push": False}

            def _fail_restore_handler(cmd: list[str]) -> CommandResult | None:
                if fail_restore_state["fail_push"] and "push" in cmd:
                    return CommandResult(cmd, 1, "", "simulated USB disconnect during restore", 0.01)
                return None

            backups_dir_2 = base / "backups_retained"
            fr_runner = FakeCommandRunner(remote_fs=pre_fs, handler=_fail_restore_handler)
            fr_adb = SafeAdbClient("adb", policy=policy, runner=fr_runner)
            fr_scope = OwnedDeviceMutationScope(
                fr_adb, serial="SER1", package_id=DEFAULT_TEST_PACKAGE, backups_dir=backups_dir_2
            )
            fr_scope.stage_text_file("game/mobile.txt", "frameRate=30\n", scratch_dir=scratch, local_name="m2.txt")
            fail_restore_state["fail_push"] = True
            td_failed = fr_scope.teardown()
            self.assertFalse(td_failed["ok"])
            self.assertEqual(len(fr_scope.retained_backups), 1)
            retained_path = Path(fr_scope.retained_backups[0])
            self.assertTrue(retained_path.is_file())
            self.assertEqual(retained_path.read_bytes(), b"frameRate=120\nschedule=1\n")


class TestCa002R2FreshLogAnchorExitInfoAndSmokeSaveIdentity(unittest.TestCase):
    """CA-002-R2 Finding #3: Remote shell date quoting contract, mandatory logcat -T anchor, stale same-PID exit-info rejection, and map/timeline save identity."""

    def test_remote_shell_date_quoting_contract_and_mandatory_logcat_timestamp_anchor(self) -> None:
        fake = FakeCommandRunner()
        adb = SafeAdbClient("adb", runner=fake)
        ts = adb.read_device_logcat_time("SER1")
        self.assertEqual(ts, "2026-12-24 12:00:00.000")

        # Verify exact remote `/system/bin/sh -c` tokenization contract
        date_call = next(c for c in fake.calls if "date" in " ".join(c))
        sh_idx = date_call.index("shell")
        remote_command_string = " ".join(date_call[sh_idx + 1 :])
        remote_tokens = shlex.split(remote_command_string)
        self.assertEqual(remote_tokens, ["date", "+%Y-%m-%d %H:%M:%S.000"])

        # `read_logcat_for_pid` rejects missing or malformed timestamp anchor (never falls back to unscoped PID logs)
        for bad_ts in ("", "   ", "not-a-timestamp", "2026-12-24"):
            with self.assertRaises(ValueError):
                adb.read_logcat_for_pid("SER1", pid=4200, since_timestamp=bad_ts)

        # Failed `adb shell date` aborts benchmark before any unscoped logcat read
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            lab_paths = LabPaths(lab_home=base / "lab")
            staged = _stage_verified_lab_apk_and_sdk_tools(lab_paths)
            save_file = base / "ca_lab_tier10.rws"
            save_file.write_text(VALID_MINIMAL_RWS_XML, encoding="utf-8")
            policy = SafetyPolicy(authorize_device_writes=True)
            props = {
                **_physical_device_adb_responses("PHYS_NODATE_01"),
                "dumpsys thermalservice": CommandResult([], 0, "Current Status: 0\n", "", 0.01),
                "dumpsys battery": CommandResult([], 0, "  USB powered: true\n  temperature: 300\n", "", 0.01),
            }

            def _bad_date_handler(cmd: list[str]) -> CommandResult | None:
                if "shell" in cmd and any("date" in tok for tok in cmd):
                    return CommandResult(cmd, 1, "", "date failed", 0.01)
                return None

            bad_date_runner = FakeCommandRunner(
                props,
                handler=_bad_date_handler,
                installed_apk_bytes=bytes(staged["apk_bytes"]),  # type: ignore[arg-type]
                installed_cert_sha256=str(staged["cert_sha256"]),
            )
            res = run_benchmark_workflow(
                SafeAdbClient("adb", policy=policy, runner=bad_date_runner),
                lab_paths=lab_paths,
                policy=policy,
                serial="PHYS_NODATE_01",
                scenario_id="ca002-nodate",
                scenario_category="normal_operation",
                population_tier=10,
                save_name="ca_lab_tier10",
                save_file=save_file,
                repeats=1,
                poll_interval_s=0.05,
                repo_root=REPO_ROOT,
                sleep_fn=lambda _s: None,
            )
            self.assertFalse(res["ok"])
            self.assertEqual(res["status"], "BLOCKED")
            self.assertTrue(any("timestamp anchor" in b for b in res["blockers"]))
            self.assertEqual(sum(1 for c in bad_date_runner.calls if "logcat" in " ".join(c)), 0)

    def test_exit_info_rejects_stale_same_pid_and_unexpected_exit_reasons(self) -> None:
        # Same PID 6200, but timestamp predates current run's `since_timestamp` -> MUST fail closed (`verified=False`)
        stale_same_pid_dump = (
            f"  ApplicationExitInfo #0:\n"
            f"    timestamp=2026-12-23 11:59:59.000 pid=6200 realUid=10311\n"
            f"    process={DEFAULT_TEST_PACKAGE} reason=10 (USER REQUESTED) status=0\n"
        )
        stale_res = parse_exit_info(
            stale_same_pid_dump,
            DEFAULT_TEST_PACKAGE,
            target_pid=6200,
            since_timestamp="2026-12-24 12:00:00.000",
        )
        self.assertFalse(stale_res.verified)
        self.assertIsNone(stale_res.crash_count)
        self.assertIn("stale same-PID", stale_res.reason or "")

        # Current-run PID and timestamp, but unexpected non-clean reasons (`UNKNOWN`, `OTHER`, `DEPENDENCY DIED`)
        for code_and_name, expected_token in (
            ("0 (UNKNOWN)", "UNKNOWN"),
            ("13 (OTHER)", "OTHER"),
            ("12 (DEPENDENCY DIED)", "DEPENDENCY_DIED"),
        ):
            unexpected_dump = (
                f"  ApplicationExitInfo #0:\n"
                f"    timestamp=2026-12-24 12:04:00.000 pid=6200 realUid=10311\n"
                f"    process={DEFAULT_TEST_PACKAGE} reason={code_and_name} status=0\n"
            )
            ures = parse_exit_info(
                unexpected_dump,
                DEFAULT_TEST_PACKAGE,
                target_pid=6200,
                since_timestamp="2026-12-24 12:00:00.000",
            )
            self.assertFalse(ures.verified)
            self.assertIn(expected_token, ures.unexpected_reasons)

    def test_smoke_rejects_wrong_save_with_same_map_size_and_verifies_dynamic_modsconfig_version(self) -> None:
        mc_xml = build_isolated_mods_config_xml(rimworld_version="1.7.5028 rev893", with_smoke_mod=True)
        self.assertIn("<version>1.7.5028 rev893</version>", mc_xml)
        self.assertNotIn("1.7.4998", mc_xml)
        parsed = parse_mods_config_xml(mc_xml)
        self.assertTrue(parsed["valid"])
        self.assertEqual(parsed["version"], "1.7.5028 rev893")
        self.assertEqual(parsed["non_core_mods"], ["thisisnotflag.colonyautonomy.smoketest"])

        # End-to-end smoke test where reload loads a DIFFERENT 250x250 colony (mismatched date & ticks) -> BLOCKED!
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            lab_paths = LabPaths(lab_home=base / "lab")
            staged = _stage_verified_lab_apk_and_sdk_tools(lab_paths)
            seed_save = base / "ca_lab_smoke_seed.rws"
            seed_save.write_text(VALID_MINIMAL_RWS_XML, encoding="utf-8")

            srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            srv.bind(("127.0.0.1", 0))
            port = srv.getsockname()[1]
            srv.listen(16)
            srv.settimeout(0.2)

            run_pid = 7205
            sim = {
                "launched": False,
                "token": "",
                "program": "Entry",
                "load_count": 0,
                "log_lines": [],
                "stop": False,
            }
            runner_ref: list[FakeCommandRunner] = []

            def _wrong_reload_agent() -> None:
                while not sim["stop"]:
                    try:
                        conn, _ = srv.accept()
                    except TimeoutError:
                        continue
                    except OSError:
                        break
                    with conn:
                        raw = conn.recv(4096).decode("utf-8", errors="replace").strip()
                        if not raw or not sim["launched"]:
                            continue
                        req = json.loads(raw)
                        if req.get("token") != sim["token"]:
                            resp: dict[str, object] = {"ok": False, "error": "unauthorized"}
                        elif req["cmd"] == "ping":
                            resp = {"ok": True, "program": sim["program"], "loading": False, "frame": 80}
                        elif req["cmd"] == "state":
                            is_second_load = int(sim["load_count"]) >= 2  # type: ignore[arg-type]
                            resp = {
                                "ok": True,
                                "program": sim["program"],
                                # Same 250x250 map dimensions, DIFFERENT colony date and ticks!
                                "ticks": 999999 if is_second_load else 142500,
                                "map": (
                                    {
                                        "index": 0,
                                        "sizeX": 250,
                                        "sizeZ": 250,
                                        "label": "Temperate Forest",
                                        "date": "12th of Decembary, 5504" if is_second_load else "6th of Aprimay, 5500",
                                    }
                                    if sim["program"] == "Playing"
                                    else None
                                ),
                            }
                        elif req["cmd"] == "speed":
                            resp = {"ok": True, "speed": "Paused"}
                        elif req["cmd"] == "save":
                            sname = req["args"]["name"]
                            if runner_ref:
                                sk = (
                                    f"/storage/emulated/0/Android/data/{DEFAULT_TEST_PACKAGE}/files/"
                                    f"{RIMWORLD_DATA_REL}/Saves/{sname}.rws"
                                )
                                runner_ref[0].remote_fs[sk] = VALID_MINIMAL_RWS_XML.encode("utf-8")
                            resp = {"ok": True, "saved": sname}
                        else:
                            resp = {"ok": False}
                        conn.sendall((json.dumps(resp) + "\n").encode("utf-8"))

            th = threading.Thread(target=_wrong_reload_agent, daemon=True)
            th.start()
            fwds: list[str] = []
            base_props = _physical_device_adb_responses("PHYS_SMK_BAD_01")

            def _handler(cmd: list[str]) -> CommandResult | None:
                joined = " ".join(cmd)
                log_lines = sim["log_lines"]
                assert isinstance(log_lines, list)
                if "dumpsys thermalservice" in joined:
                    return CommandResult(cmd, 0, "Current Status: 0\n", "", 0.01)
                if "dumpsys battery" in joined:
                    return CommandResult(cmd, 0, "  USB powered: true\n  temperature: 305\n", "", 0.01)
                if "forward --list" in joined:
                    return CommandResult(cmd, 0, "\n".join(fwds) + ("\n" if fwds else ""), "", 0.01)
                if "forward --no-rebind" in joined:
                    fwds.append(f"PHYS_SMK_BAD_01 {cmd[-2]} {cmd[-1]}")
                    return CommandResult(cmd, 0, "", "", 0.01)
                if "forward --remove" in joined:
                    fwds.clear()
                    return CommandResult(cmd, 0, "", "", 0.01)
                if len(cmd) >= 6 and cmd[3] == "push":
                    src, dst = Path(cmd[4]), cmd[5]
                    if dst.endswith("/game/agent.txt"):
                        sim["token"] = src.read_text(encoding="utf-8").strip().split()[1]
                    elif dst.endswith("/game/perfcmd.txt"):
                        txt = src.read_text(encoding="utf-8")
                        if "load=" in txt:
                            sim["load_count"] = int(sim["load_count"]) + 1  # type: ignore[arg-type]
                            sim["program"] = "Playing"
                        elif "menu=1" in txt:
                            sim["program"] = "Entry"
                    return None
                if "am start -n" in joined:
                    sim["launched"] = True
                    sim["program"] = "Entry"
                    log_lines.append(
                        f"12-24 12:00:10.000  {run_pid}  7120 I port17  : [mobile] main menu 10.0 s after the runtime started"
                    )
                    return CommandResult(cmd, 0, "Starting: Intent\n", "", 0.01)
                if "am force-stop" in joined:
                    sim["launched"] = False
                    return CommandResult(cmd, 0, "", "", 0.01)
                if "shell pidof" in joined:
                    return CommandResult(cmd, 0, f"{run_pid}\n" if sim["launched"] else "", "", 0.01)
                if f"--pid={run_pid}" in joined and "logcat" in joined:
                    return CommandResult(cmd, 0, "\n".join(log_lines) + "\n", "", 0.01)
                if "dumpsys activity exit-info" in joined:
                    return CommandResult(
                        cmd,
                        0,
                        f"  ApplicationExitInfo #0:\n"
                        f"    timestamp=2026-12-24 12:01:00.000 pid={run_pid}\n"
                        f"    process={DEFAULT_TEST_PACKAGE} reason=10 (USER REQUESTED) status=0\n",
                        "",
                        0.01,
                    )
                return None

            try:
                policy = SafetyPolicy(authorize_device_writes=True)
                fr = FakeCommandRunner(
                    responses=base_props,
                    handler=_handler,
                    installed_apk_bytes=bytes(staged["apk_bytes"]),  # type: ignore[arg-type]
                    installed_cert_sha256=str(staged["cert_sha256"]),
                )
                runner_ref.append(fr)
                bad_smoke = run_smoke_workflow(
                    SafeAdbClient("adb", policy=policy, runner=fr, owned_forwards_file=lab_paths.owned_forwards_file),
                    lab_paths=lab_paths,
                    policy=policy,
                    serial="PHYS_SMK_BAD_01",
                    with_smoke_mod=False,
                    seed_save_file=seed_save,
                    local_port=port,
                    poll_interval_s=0.05,
                    repo_root=REPO_ROOT,
                    sleep_fn=lambda _s: None,
                )
            finally:
                sim["stop"] = True
                th.join(timeout=2.0)
                srv.close()

            self.assertFalse(bad_smoke["ok"])
            self.assertEqual(bad_smoke["status"], "BLOCKED")
            self.assertFalse(bad_smoke["save_roundtrip_verified"])
            self.assertEqual(bad_smoke["substeps"]["save_load_roundtrip"]["status"], "BLOCKED")


class TestCa002R2BenchmarkWorkloadContinuityAndStrictRedaction(unittest.TestCase):
    """CA-002-R2 Finding #4: Colonist-count & graphics binding, gap/duplicate continuity detection, and zero unbacked metadata fallbacks."""

    def test_benchmark_rejects_wrong_colonist_count_missing_graphics_and_gapped_or_duplicate_intervals(self) -> None:
        # 1. Unit check on `aggregate_steady_state_samples` with duplicate timestamps and missing 5s intervals
        dup_log = _render_stock_benchmark_log(4200, elapsed_points=(35.0, 35.0, 35.0))
        agg_dup = aggregate_steady_state_samples(
            parse_perf_log_lines(dup_log, expected_pid=4200), warmup_seconds=30.0, measurement_seconds=15.0
        )
        self.assertFalse(agg_dup["continuity_valid"])
        self.assertEqual(agg_dup["duplicate_sample_count"], 2)
        self.assertEqual(agg_dup["observed_duration_s"], 5.0)

        gap_log = _render_stock_benchmark_log(4200, elapsed_points=(35.0, 40.0, 60.0))
        agg_gap = aggregate_steady_state_samples(
            parse_perf_log_lines(gap_log, expected_pid=4200), warmup_seconds=30.0, measurement_seconds=30.0
        )
        self.assertFalse(agg_gap["continuity_valid"])
        self.assertEqual(agg_gap["gap_count"], 1)
        # 3 distinct 5s samples cover only 15.0s of actual measured time, NOT (60 - 35) + 5 = 30.0s!
        self.assertEqual(agg_gap["observed_duration_s"], 15.0)

        # 2. End-to-end `run_benchmark_workflow` rejects mismatched colonist count, missing graphics logs, and gapped intervals
        for case_name, colonists, include_gfx, points in (
            ("wrong_colonist_count", 3, True, (15.0, 35.0, 40.0, 45.0)),
            ("missing_runtime_graphics", 10, False, (15.0, 35.0, 40.0, 45.0)),
            ("gapped_steady_state_window", 10, True, (15.0, 35.0, 55.0)),
        ):
            with self.subTest(case=case_name):
                with tempfile.TemporaryDirectory() as tmp:
                    base = Path(tmp)
                    lab_paths = LabPaths(lab_home=base / "lab")
                    staged = _stage_verified_lab_apk_and_sdk_tools(lab_paths)
                    save_file = base / "ca_lab_t10.rws"
                    save_file.write_text(VALID_MINIMAL_RWS_XML, encoding="utf-8")
                    base_props = _physical_device_adb_responses("PHYS_BMK_CHK_01")
                    st = {"running": False, "pid": 5301, "save": "ca_lab_t10"}

                    def _case_handler(cmd: list[str]) -> CommandResult | None:
                        joined = " ".join(cmd)
                        if "dumpsys thermalservice" in joined:
                            return CommandResult(cmd, 0, "Current Status: 0\n", "", 0.01)
                        if "dumpsys battery" in joined:
                            return CommandResult(cmd, 0, "  USB powered: true\n  temperature: 315\n", "", 0.01)
                        if len(cmd) >= 6 and cmd[3] == "push" and cmd[5].endswith("/game/perftest.txt"):
                            for ln in Path(cmd[4]).read_text(encoding="utf-8").splitlines():
                                if ln.startswith("load "):
                                    st["save"] = ln.split(" ", 1)[1].strip()
                            return None
                        if "am start -n" in joined:
                            st["running"] = True
                            return CommandResult(cmd, 0, "Starting: Intent\n", "", 0.01)
                        if "am force-stop" in joined:
                            st["running"] = False
                            return CommandResult(cmd, 0, "", "", 0.01)
                        if "shell pidof" in joined:
                            return CommandResult(cmd, 0, f"{st['pid']}\n" if st["running"] else "", "", 0.01)
                        if "dumpsys meminfo" in joined:
                            return CommandResult(
                                cmd,
                                0,
                                f"** MEMINFO in pid {st['pid']} [{DEFAULT_TEST_PACKAGE}] **\n"
                                "  Native Heap   400000\n  Graphics   200000\nTOTAL PSS:   1800000   TOTAL RSS:   2100000\n",
                                "",
                                0.01,
                            )
                        if "dumpsys gfxinfo" in joined:
                            return CommandResult(cmd, 0, "---PROFILEDATA---\n---PROFILEDATA---\n", "", 0.01)
                        if "logcat" in joined and f"--pid={st['pid']}" in joined:
                            return CommandResult(
                                cmd,
                                0,
                                _render_stock_benchmark_log(
                                    int(st["pid"]),  # type: ignore[arg-type]
                                    save_name=str(st["save"]),
                                    colonists=colonists,
                                    all_pawns=max(colonists, 10),
                                    include_graphics_logs=include_gfx,
                                    elapsed_points=points,
                                ),
                                "",
                                0.01,
                            )
                        if "dumpsys activity exit-info" in joined:
                            return CommandResult(
                                cmd,
                                0,
                                f"  ApplicationExitInfo #0:\n"
                                f"    timestamp=2026-12-24 12:05:00.000 pid={st['pid']}\n"
                                f"    process={DEFAULT_TEST_PACKAGE} reason=10 (USER REQUESTED) status=0\n",
                                "",
                                0.01,
                            )
                        return None

                    policy = SafetyPolicy(authorize_device_writes=True)
                    fr = FakeCommandRunner(
                        responses=base_props,
                        handler=_case_handler,
                        installed_apk_bytes=bytes(staged["apk_bytes"]),  # type: ignore[arg-type]
                        installed_cert_sha256=str(staged["cert_sha256"]),
                    )
                    res = run_benchmark_workflow(
                        SafeAdbClient("adb", policy=policy, runner=fr),
                        lab_paths=lab_paths,
                        policy=policy,
                        serial="PHYS_BMK_CHK_01",
                        scenario_id=f"ca002-{case_name}",
                        scenario_category="normal_operation",
                        population_tier=10,
                        save_name="ca_lab_t10",
                        save_file=save_file,
                        repeats=1,
                        warmup_seconds=30.0,
                        measurement_seconds=15.0,
                        poll_interval_s=0.05,
                        repo_root=REPO_ROOT,
                        sleep_fn=lambda _s: None,
                    )
                    self.assertFalse(res["ok"], msg=f"Case {case_name} should have been rejected!")
                    self.assertEqual(res["status"], "BLOCKED")

    def test_redactor_rejects_incomplete_repeat_suite_mismatched_pss_pid_and_unbacked_caller_metadata(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            lab_paths = LabPaths(lab_home=base / "lab")
            staged = _stage_verified_lab_apk_and_sdk_tools(lab_paths)
            save_file = base / "ca_lab_t10.rws"
            save_file.write_text(VALID_MINIMAL_RWS_XML, encoding="utf-8")
            base_props = _physical_device_adb_responses("PHYS_REDACT_01")
            st = {"running": False, "idx": 0, "pid": 0, "save": "ca_lab_t10"}

            def _ok_suite_handler(cmd: list[str]) -> CommandResult | None:
                joined = " ".join(cmd)
                if "dumpsys thermalservice" in joined:
                    return CommandResult(cmd, 0, "Current Status: 0\n", "", 0.01)
                if "dumpsys battery" in joined:
                    return CommandResult(cmd, 0, "  USB powered: true\n  temperature: 315\n", "", 0.01)
                if len(cmd) >= 6 and cmd[3] == "push" and cmd[5].endswith("/game/perftest.txt"):
                    for ln in Path(cmd[4]).read_text(encoding="utf-8").splitlines():
                        if ln.startswith("load "):
                            st["save"] = ln.split(" ", 1)[1].strip()
                    return None
                if "am start -n" in joined:
                    st["idx"] = int(st["idx"]) + 1  # type: ignore[arg-type]
                    st["pid"] = 6100 + int(st["idx"])  # type: ignore[arg-type]
                    st["running"] = True
                    return CommandResult(cmd, 0, "Starting: Intent\n", "", 0.01)
                if "am force-stop" in joined:
                    st["running"] = False
                    return CommandResult(cmd, 0, "", "", 0.01)
                if "shell pidof" in joined:
                    return CommandResult(cmd, 0, f"{st['pid']}\n" if st["running"] else "", "", 0.01)
                if "dumpsys meminfo" in joined:
                    return CommandResult(
                        cmd,
                        0,
                        f"** MEMINFO in pid {st['pid']} [{DEFAULT_TEST_PACKAGE}] **\n"
                        "  Native Heap   512000\n  Graphics   262144\nTOTAL PSS:   2048000   TOTAL RSS:   2560000\n",
                        "",
                        0.01,
                    )
                if "dumpsys gfxinfo" in joined:
                    return CommandResult(cmd, 0, "---PROFILEDATA---\n---PROFILEDATA---\n", "", 0.01)
                if "logcat" in joined and f"--pid={st['pid']}" in joined:
                    return CommandResult(
                        cmd,
                        0,
                        _render_stock_benchmark_log(int(st["pid"]), save_name=str(st["save"]), colonists=10),  # type: ignore[arg-type]
                        "",
                        0.01,
                    )
                if "dumpsys activity exit-info" in joined:
                    return CommandResult(
                        cmd,
                        0,
                        f"  ApplicationExitInfo #0:\n"
                        f"    timestamp=2026-12-24 12:05:00.000 pid={st['pid']}\n"
                        f"    process={DEFAULT_TEST_PACKAGE} reason=10 (USER REQUESTED) status=0\n",
                        "",
                        0.01,
                    )
                return None

            policy = SafetyPolicy(authorize_device_writes=True)
            fr = FakeCommandRunner(
                responses=base_props,
                handler=_ok_suite_handler,
                installed_apk_bytes=bytes(staged["apk_bytes"]),  # type: ignore[arg-type]
                installed_cert_sha256=str(staged["cert_sha256"]),
            )
            suite = run_benchmark_workflow(
                SafeAdbClient("adb", policy=policy, runner=fr),
                lab_paths=lab_paths,
                policy=policy,
                serial="PHYS_REDACT_01",
                scenario_id="ca002-redact-strict",
                scenario_category="normal_operation",
                population_tier=10,
                save_name="ca_lab_t10",
                save_file=save_file,
                repeats=3,
                warmup_seconds=30.0,
                measurement_seconds=15.0,
                poll_interval_s=0.05,
                repo_root=REPO_ROOT,
                sleep_fn=lambda _s: None,
            )
            self.assertTrue(suite["ok"], msg=f"Suite failed: {suite['blockers']}")
            suite_dir = lab_paths.private_runs_dir / suite["run_id"]
            r1_dir = suite_dir / "repeat_01"

            # 1. Minimal `meta.json` with ONLY `report_id` succeeds because all fields come from captured evidence!
            min_meta = base / "min_meta.json"
            min_meta.write_text(json.dumps({"report_id": "ca002-evidence-only-ok"}), encoding="utf-8")
            ok_exp = redact_private_bundle_to_public_report(
                private_bundle_dir=r1_dir,
                metadata_file=min_meta,
                output_path=base / "pub" / "evidence_only.json",
                repo_root=REPO_ROOT,
            )
            self.assertTrue(ok_exp["ok"], msg=f"Minimal-meta export failed: {ok_exp.get('errors')}")

            # 2. Every unbacked or conflicting caller metadata override MUST be rejected!
            for bad_field, bad_value in (
                ("upstream_commit", "0" * 40),
                ("ca_commit", "f" * 40),
                ("rimworld_version", "1.7.4998"),
                ("active_mods", ["some.unauthorized.mod"]),
                ("animal_count", 99),
                ("save_roundtrip_verified", True),
                ("artifact_sha256", "sha256:" + ("9" * 64)),
            ):
                bad_meta = base / f"bad_{bad_field}.json"
                bad_meta.write_text(
                    json.dumps({"report_id": f"ca002-bad-{bad_field}", bad_field: bad_value}),
                    encoding="utf-8",
                )
                bad_exp = redact_private_bundle_to_public_report(
                    private_bundle_dir=r1_dir,
                    metadata_file=bad_meta,
                    output_path=base / "pub" / f"bad_{bad_field}.json",
                    repo_root=REPO_ROOT,
                )
                self.assertFalse(bad_exp["ok"], msg=f"Caller override {bad_field}={bad_value!r} should be rejected!")

            # 3. Incomplete multi-repeat parent `run_summary.json` (`repeats_completed=1` of `3`) -> rejected!
            summary_path = suite_dir / "run_summary.json"
            orig_summary = summary_path.read_text(encoding="utf-8")
            incomplete_summary = json.loads(orig_summary)
            incomplete_summary["ok"] = False
            incomplete_summary["repeats_completed"] = 1
            summary_path.write_text(json.dumps(incomplete_summary), encoding="utf-8")
            inc_exp = redact_private_bundle_to_public_report(
                private_bundle_dir=r1_dir,
                metadata_file=min_meta,
                output_path=base / "pub" / "incomplete.json",
                repo_root=REPO_ROOT,
            )
            self.assertFalse(inc_exp["ok"])
            self.assertTrue(any("multi-repeat suite" in e for e in inc_exp["errors"]))
            summary_path.write_text(orig_summary, encoding="utf-8")

            # 4. Mismatched `meminfo.captured_pid != run_pid` -> rejected!
            ev_path = r1_dir / "captured_evidence.json"
            ev_data = json.loads(ev_path.read_text(encoding="utf-8"))
            ev_data["meminfo"]["captured_pid"] = 99999
            ev_path.write_text(json.dumps(ev_data), encoding="utf-8")
            pid_exp = redact_private_bundle_to_public_report(
                private_bundle_dir=r1_dir,
                metadata_file=min_meta,
                output_path=base / "pub" / "wrong_pid.json",
                repo_root=REPO_ROOT,
            )
            self.assertFalse(pid_exp["ok"])
            self.assertTrue(any("Android PSS captured while PID" in e for e in pid_exp["errors"]))


class TestCa002R2GameInputsHarmonyAndProvenanceAttestation(unittest.TestCase):
    """CA-002-R2 Finding #5: Complete 18-file Port17 input validation, empty/revision Version.txt checks, Harmony 3.0.4 PE check, and owner provenance attestation."""

    def test_verify_rimworld_installation_validates_all_upstream_inputs_empty_version_exact_revision_harmony_304_and_owner_attestation(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            good_harmony = _write_valid_harmony_304_dll(base / "harmony_ok" / "0Harmony.dll")

            # 1. Empty or whitespace-only `Version.txt` fails cleanly without IndexError
            for idx, empty_content in enumerate(("", "\n   \n")):
                rw_empty = _populate_valid_rimworld_5028_dir(base / f"rw_empty_{idx}", version_line=empty_content)
                res_empty = verify_rimworld_installation(
                    rw_empty, good_harmony, repo_root=REPO_ROOT, provenance_attested=True
                )
                self.assertFalse(res_empty["ok"])
                self.assertTrue(any("Version.txt is empty" in e for e in res_empty["errors"]))

            # 2. Missing `rev893` OR unknown newer build `1.7.5099 rev999` both fail closed (zero warning fallback)
            for idx, bad_ver in enumerate(("1.7.5028\n", "1.7.5028 rev800\n", "1.7.5099 rev999\n")):
                rw_ver = _populate_valid_rimworld_5028_dir(base / f"rw_badver_{idx}", version_line=bad_ver)
                res_ver = verify_rimworld_installation(
                    rw_ver, good_harmony, repo_root=REPO_ROOT, provenance_attested=True
                )
                self.assertFalse(res_ver["ok"], msg=f"Version {bad_ver!r} should have failed closed!")

            # 3. Missing any upstream-required file (Assets.zip, runtimeconfig, Data/Core/About/About.xml, imgui.dll) fails closed
            for idx, rel_to_remove in enumerate(
                ("Assets.zip", "RimWorld.runtimeconfig.json", "imgui.dll", "Data/Core/About/About.xml")
            ):
                rw_miss = _populate_valid_rimworld_5028_dir(base / f"rw_miss_{idx}")
                (rw_miss / rel_to_remove).unlink()
                res_miss = verify_rimworld_installation(
                    rw_miss, good_harmony, repo_root=REPO_ROOT, provenance_attested=True
                )
                self.assertFalse(res_miss["ok"], msg=f"Missing {rel_to_remove} should fail!")

            # 4. Non-PE `0Harmony.dll` or wrong Harmony version (`2.3.3`) fails closed
            fake_harmony = base / "bad_harmony" / "0Harmony.dll"
            fake_harmony.parent.mkdir(parents=True, exist_ok=True)
            fake_harmony.write_bytes(b"not-a-pe-assembly")
            self.assertFalse(verify_harmony_assembly(fake_harmony)["verified"])

            wrong_ver_harmony = _write_valid_harmony_304_dll(
                base / "harmony_233" / "0Harmony.dll", version_text="2.3.3"
            )
            self.assertFalse(verify_harmony_assembly(wrong_ver_harmony)["verified"])

            # 5. Technical inputs valid WITHOUT `provenance_attested=True` -> `technical_inputs_valid=True`, `ok=False`!
            rw_valid = _populate_valid_rimworld_5028_dir(base / "rw_valid")
            res_unattested = verify_rimworld_installation(
                rw_valid, good_harmony, repo_root=REPO_ROOT, provenance_attested=False
            )
            self.assertTrue(res_unattested["technical_inputs_valid"])
            self.assertFalse(res_unattested["lawful_provenance_attested"])
            self.assertFalse(res_unattested["ok"])
            self.assertTrue(any("attest-lawful-local-install" in e for e in res_unattested["errors"]))

            # With explicit owner provenance attestation -> `ok=True`
            res_attested = verify_rimworld_installation(
                rw_valid, good_harmony, repo_root=REPO_ROOT, provenance_attested=True
            )
            self.assertTrue(res_attested["technical_inputs_valid"])
            self.assertTrue(res_attested["lawful_provenance_attested"])
            self.assertTrue(res_attested["ok"], msg=f"Unexpected errors: {res_attested['errors']}")
            self.assertEqual(len(res_attested["input_digests"]), 19)  # 18 RimWorld files + 0Harmony.dll


# ==============================================================================
# CA-002-R3 Focused Regression Test Suites (Provenance, Animal Accuracy & Host Toolchain)
# ==============================================================================


class TestCa002R3ProvenanceAnimalAccuracyAndHostToolchain(unittest.TestCase):
    """CA-002-R3 conditional review fixes: dirty-checkout non-certification, manifest-to-lock binding, PortSetup rules hash, split-APK rejection, non-colonist vs animal_count, ECMA-335 CLI metadata, and Windows JAVA_HOME."""

    def test_dirty_upstream_build_is_never_marked_official_or_accepted_for_live_qualification(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            lab_paths = LabPaths(lab_home=base / "lab")
            staged = _stage_verified_lab_apk_and_sdk_tools(lab_paths, cert_seed=b"dirty-build-key-v1")
            expected_cert_sha = str(staged["cert_sha256"])
            good_apk_bytes = bytes(staged["apk_bytes"])  # type: ignore[arg-type]

            rw_dir = _populate_valid_rimworld_5028_dir(base / "rw5028")
            harmony = _write_valid_harmony_304_dll(base / "0Harmony.dll")
            fake_bash = base / "bash.exe"
            fake_bash.write_text("stub", encoding="utf-8")
            lab_paths.upstream_port17.mkdir(parents=True, exist_ok=True)
            lab_paths.keystore_path.write_bytes(b"dedicated-calab-jks")

            lock = load_port17_lock(REPO_ROOT)
            dirty_p17_stub = {
                "ok": True,
                "status": "NOT_TESTED",
                "official_evidence_eligible": False,
                "pinned_commit_sha": lock["pinned_commit_sha"],
                "actual_commit_sha": lock["pinned_commit_sha"],
                "pinned_tree_sha": lock["pinned_tree_sha"],
                "actual_tree_sha": lock["pinned_tree_sha"],
                "dirty": True,
                "errors": [],
                "warnings": ["Port17 checkout is dirty (--allow-local-dirty enabled)."],
            }

            def _dirty_build_handler(cmd: list[str]) -> CommandResult | None:
                if "-list" in cmd and "-keystore" in cmd:
                    return CommandResult(cmd, 0, _format_keytool_sha256(expected_cert_sha), "", 0.01)
                if cmd[-1] == "host/build.sh":
                    out_apk = lab_paths.upstream_port17 / "build" / "port17-tester-test.apk"
                    out_apk.parent.mkdir(parents=True, exist_ok=True)
                    out_apk.write_bytes(good_apk_bytes)
                    return CommandResult(cmd, 0, "built\n", "", 0.05)
                if "dump" in cmd and "badging" in cmd:
                    return CommandResult(cmd, 0, f"package: name='{DEFAULT_TEST_PACKAGE}'\n", "", 0.01)
                if "verify" in cmd and "--print-certs" in cmd:
                    raw_ok = expected_cert_sha.split(":", 1)[1]
                    return CommandResult(cmd, 0, f"Signer #1 certificate SHA-256 digest: {raw_ok}\n", "", 0.01)
                return None

            policy_dirty = SafetyPolicy(authorize_key_creation=True, allow_local_dirty=True, authorize_device_writes=True)
            with (
                mock.patch("tools.device_lab.builder.verify_port17_checkout", return_value=dirty_p17_stub),
                mock.patch.dict(os.environ, {"PORT17_KS_PASS": "secret-ks-pass"}),
            ):
                dirty_build = build_port17_test_apk(
                    lab_paths=lab_paths,
                    policy=policy_dirty,
                    rimworld_dir=rw_dir,
                    harmony_dll=harmony,
                    provenance_attested=True,
                    bash_binary=str(fake_bash),
                    repo_root=REPO_ROOT,
                    dry_run=False,
                    runner=FakeCommandRunner(handler=_dirty_build_handler),
                )

            self.assertTrue(dirty_build["ok"])
            # MUST NOT label dirty checkout build as LOCAL_VERIFIED or official_evidence_eligible!
            self.assertEqual(dirty_build["status"], "NOT_TESTED")
            self.assertFalse(dirty_build["official_evidence_eligible"])
            self.assertTrue(dirty_build["upstream_dirty"])

            manifest_data = load_trusted_build_manifest(lab_paths.build_manifest_path(DEFAULT_TEST_PACKAGE))
            self.assertFalse(manifest_data["official_evidence_eligible"])
            self.assertTrue(manifest_data["upstream_dirty"])
            lock_ok, lock_errs = verify_build_manifest_against_lock(
                manifest_data, lock, expected_package_id=DEFAULT_TEST_PACKAGE
            )
            self.assertFalse(lock_ok)
            self.assertTrue(any("official_evidence_eligible" in e for e in lock_errs))

            # Attempting live benchmark or smoke against this dirty build manifest MUST block before device writes!
            save_file = base / "ca_lab_t10.rws"
            save_file.write_text(VALID_MINIMAL_RWS_XML, encoding="utf-8")
            fr = FakeCommandRunner(
                _physical_device_adb_responses("PHYS_DIRTY_01"),
                installed_apk_bytes=good_apk_bytes,
                installed_cert_sha256=expected_cert_sha,
            )
            adb = SafeAdbClient("adb", policy=policy_dirty, runner=fr)
            bench_dirty = run_benchmark_workflow(
                adb,
                lab_paths=lab_paths,
                policy=policy_dirty,
                serial="PHYS_DIRTY_01",
                scenario_id="ca002-dirty-reject",
                scenario_category="normal_operation",
                population_tier=10,
                save_name="ca_lab_t10",
                save_file=save_file,
                repo_root=REPO_ROOT,
            )
            self.assertFalse(bench_dirty["ok"])
            self.assertEqual(bench_dirty["status"], "BLOCKED")
            self.assertFalse(bench_dirty["official_evidence_eligible"])
            self.assertEqual(sum(1 for c in fr.calls if "push" in c or "start" in c), 0)

    def test_live_runs_reject_missing_or_lock_mismatched_manifest_even_with_explicit_digest_and_cert(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            lab_paths = LabPaths(lab_home=base / "lab")
            staged = _stage_verified_lab_apk_and_sdk_tools(lab_paths)
            apk_sha = str(staged["apk_sha256"])
            cert_sha = str(staged["cert_sha256"])
            manifest_path = Path(staged["manifest_path"])  # type: ignore[arg-type]
            orig_manifest_txt = manifest_path.read_text(encoding="utf-8")

            save_file = base / "ca_lab_t10.rws"
            save_file.write_text(VALID_MINIMAL_RWS_XML, encoding="utf-8")
            policy = SafetyPolicy(authorize_device_writes=True)
            props = {
                **_physical_device_adb_responses("PHYS_PROV_01"),
                "dumpsys thermalservice": CommandResult([], 0, "Current Status: 0\n", "", 0.01),
                "dumpsys battery": CommandResult([], 0, "  USB powered: true\n  temperature: 305\n", "", 0.01),
            }

            # 1. Missing build manifest + explicit digest/cert MUST still block official live run!
            manifest_path.unlink()
            fr_no_man = FakeCommandRunner(
                props,
                installed_apk_bytes=bytes(staged["apk_bytes"]),  # type: ignore[arg-type]
                installed_cert_sha256=cert_sha,
            )
            res_no_man = run_benchmark_workflow(
                SafeAdbClient("adb", policy=policy, runner=fr_no_man),
                lab_paths=lab_paths,
                policy=policy,
                serial="PHYS_PROV_01",
                expected_apk_sha256=apk_sha,
                trusted_signing_cert_sha256=cert_sha,
                scenario_id="ca002-unmanifested",
                scenario_category="normal_operation",
                population_tier=10,
                save_name="ca_lab_t10",
                save_file=save_file,
                repo_root=REPO_ROOT,
            )
            self.assertFalse(res_no_man["ok"])
            self.assertEqual(res_no_man["status"], "BLOCKED")
            self.assertFalse(res_no_man["official_evidence_eligible"])

            # 2. Manifest mismatching pinned lock on upstream_commit, rimworld_version_full, dotnet_runtime_version, or modprep_rules_version MUST block!
            for tamper_key, tamper_val in (
                ("upstream_commit", "26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac"),
                ("rimworld_version_full", "1.7.4998 rev312"),
                ("dotnet_runtime_version", "10.0.1"),
                ("modprep_rules_version", 14),
            ):
                tampered = json.loads(orig_manifest_txt)
                tampered[tamper_key] = tamper_val
                manifest_path.write_text(json.dumps(tampered), encoding="utf-8")
                fr_tampered = FakeCommandRunner(
                    props,
                    installed_apk_bytes=bytes(staged["apk_bytes"]),  # type: ignore[arg-type]
                    installed_cert_sha256=cert_sha,
                )
                res_t = run_benchmark_workflow(
                    SafeAdbClient("adb", policy=policy, runner=fr_tampered),
                    lab_paths=lab_paths,
                    policy=policy,
                    serial="PHYS_PROV_01",
                    scenario_id=f"ca002-mismatch-{tamper_key}",
                    scenario_category="normal_operation",
                    population_tier=10,
                    save_name="ca_lab_t10",
                    save_file=save_file,
                    repo_root=REPO_ROOT,
                )
                self.assertFalse(res_t["ok"], msg=f"Manifest tamper {tamper_key}={tamper_val!r} should block!")
                self.assertEqual(res_t["status"], "BLOCKED")
                self.assertEqual(sum(1 for c in fr_tampered.calls if "push" in c or "start" in c), 0)

    def test_port_setup_rules_hash_matches_apk_assets_version_and_split_apks_are_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            lab_paths = LabPaths(lab_home=base / "lab")
            # Build APK + manifest with rules hash `fedcba9876543210`
            staged = _stage_verified_lab_apk_and_sdk_tools(
                lab_paths, port_setup_rules_hash="fedcba9876543210"
            )
            apk_path = Path(staged["apk_path"])  # type: ignore[arg-type]
            self.assertEqual(extract_apk_port_setup_version(apk_path)["rules_hash"], "fedcba9876543210")

            save_file = base / "ca_lab_seed.rws"
            save_file.write_text(VALID_MINIMAL_RWS_XML, encoding="utf-8")
            policy = SafetyPolicy(authorize_device_writes=True)
            props = {
                **_physical_device_adb_responses("PHYS_SPLIT_01"),
                "dumpsys thermalservice": CommandResult([], 0, "Current Status: 0\n", "", 0.01),
                "dumpsys battery": CommandResult([], 0, "  USB powered: true\n  temperature: 300\n", "", 0.01),
            }

            # 1. On-device `game/port-setup.txt` has stale rules hash `0123456789abcdef` != APK `fedcba9876543210` -> BLOCKED / LOCAL_REQUIRED!
            stale_rules_runner = FakeCommandRunner(
                props,
                remote_fs=_default_imported_remote_fs(),  # has `0123456789abcdef`
                installed_apk_bytes=bytes(staged["apk_bytes"]),  # type: ignore[arg-type]
                installed_cert_sha256=str(staged["cert_sha256"]),
            )
            res_stale_rules = run_smoke_workflow(
                SafeAdbClient("adb", policy=policy, runner=stale_rules_runner),
                lab_paths=lab_paths,
                policy=policy,
                serial="PHYS_SPLIT_01",
                seed_save_file=save_file,
                repo_root=REPO_ROOT,
            )
            self.assertFalse(res_stale_rules["ok"])
            self.assertEqual(res_stale_rules["status"], "LOCAL_REQUIRED")
            self.assertTrue(any("fedcba9876543210" in b for b in res_stale_rules["blockers"]))
            self.assertEqual(sum(1 for c in stale_rules_runner.calls if "push" in c or "start" in c), 0)

            # 2. Unexpected split APK returned by `pm path` MUST be rejected with PermissionError / BLOCKED!
            split_props = {
                **props,
                f"pm path {DEFAULT_TEST_PACKAGE}": CommandResult(
                    [],
                    0,
                    f"package:/data/app/~~{DEFAULT_TEST_PACKAGE}~~/base.apk\n"
                    f"package:/data/app/~~{DEFAULT_TEST_PACKAGE}~~/split_unverified.apk\n",
                    "",
                    0.01,
                ),
            }
            split_runner = FakeCommandRunner(
                split_props,
                installed_apk_bytes=bytes(staged["apk_bytes"]),  # type: ignore[arg-type]
                installed_cert_sha256=str(staged["cert_sha256"]),
            )
            split_adb = SafeAdbClient("adb", policy=policy, runner=split_runner)
            with self.assertRaises(PermissionError):
                split_adb.verify_installed_lab_apk(
                    "PHYS_SPLIT_01",
                    DEFAULT_TEST_PACKAGE,
                    build_manifest_path=Path(staged["manifest_path"]),  # type: ignore[arg-type]
                    apksigner_binary=Path(staged["apksigner_path"]),  # type: ignore[arg-type]
                    aapt2_binary=Path(staged["aapt2_path"]),  # type: ignore[arg-type]
                )
            res_split_smoke = run_smoke_workflow(
                split_adb,
                lab_paths=lab_paths,
                policy=policy,
                serial="PHYS_SPLIT_01",
                seed_save_file=save_file,
                repo_root=REPO_ROOT,
            )
            self.assertFalse(res_split_smoke["ok"])
            self.assertEqual(res_split_smoke["status"], "BLOCKED")
            self.assertTrue(any("split" in b.lower() for b in res_split_smoke["blockers"]))

    def test_non_colonist_pawns_are_never_labeled_animal_count_and_unmeasured_animals_block_public_export(self) -> None:
        # 1. Unit check on `parse_trusted_animal_count`
        stock_12_10 = _render_stock_benchmark_log(4200, colonists=10, all_pawns=12)
        cnt_unknown, src_unknown = parse_trusted_animal_count(
            stock_12_10, expected_pid=4200, expected_all_pawns=12, expected_colonists=10
        )
        self.assertIsNone(cnt_unknown)
        self.assertEqual(src_unknown, "unknown_unmeasured_non_colonist_pawns")

        # Bounded trusted game-side telemetry distinguishes 1 prisoner + 1 animal (`animals=1`, NOT `2`)
        telem_12_10_1 = _render_stock_benchmark_log(4200, colonists=10, all_pawns=12, trusted_animal_count=1)
        cnt_telem, src_telem = parse_trusted_animal_count(
            telem_12_10_1, expected_pid=4200, expected_all_pawns=12, expected_colonists=10
        )
        self.assertEqual(cnt_telem, 1)
        self.assertEqual(src_telem, "game_side_telemetry")

        # Inconsistent telemetry (`animals=5 > 12 - 10`) is rejected -> falls back to `None`
        bad_telem = _render_stock_benchmark_log(4200, colonists=10, all_pawns=12, trusted_animal_count=5)
        cnt_bad, _ = parse_trusted_animal_count(
            bad_telem, expected_pid=4200, expected_all_pawns=12, expected_colonists=10
        )
        self.assertIsNone(cnt_bad)

        # 2. End-to-end benchmark run with `all_pawns=12, colonists=10` and NO game-side animal taxonomy
        #    keeps `observed_animal_count = None` and BLOCKS `redact-report` public export!
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            lab_paths = LabPaths(lab_home=base / "lab")
            staged = _stage_verified_lab_apk_and_sdk_tools(lab_paths)
            save_file = base / "ca_lab_t10_mixed.rws"
            save_file.write_text(VALID_MINIMAL_RWS_XML, encoding="utf-8")
            base_props = _physical_device_adb_responses("PHYS_ANIM_01")
            st = {"running": False, "pid": 6401, "save": "ca_lab_t10_mixed"}

            def _mixed_pawns_handler(cmd: list[str]) -> CommandResult | None:
                joined = " ".join(cmd)
                if "dumpsys thermalservice" in joined:
                    return CommandResult(cmd, 0, "Current Status: 0\n", "", 0.01)
                if "dumpsys battery" in joined:
                    return CommandResult(cmd, 0, "  USB powered: true\n  temperature: 312\n", "", 0.01)
                if len(cmd) >= 6 and cmd[3] == "push" and cmd[5].endswith("/game/perftest.txt"):
                    for ln in Path(cmd[4]).read_text(encoding="utf-8").splitlines():
                        if ln.startswith("load "):
                            st["save"] = ln.split(" ", 1)[1].strip()
                    return None
                if "am start -n" in joined:
                    st["running"] = True
                    return CommandResult(cmd, 0, "Starting: Intent\n", "", 0.01)
                if "am force-stop" in joined:
                    st["running"] = False
                    return CommandResult(cmd, 0, "", "", 0.01)
                if "shell pidof" in joined:
                    return CommandResult(cmd, 0, f"{st['pid']}\n" if st["running"] else "", "", 0.01)
                if "dumpsys meminfo" in joined:
                    return CommandResult(
                        cmd,
                        0,
                        f"** MEMINFO in pid {st['pid']} [{DEFAULT_TEST_PACKAGE}] **\n"
                        "  Native Heap   512000\n  Graphics   262144\nTOTAL PSS:   2048000   TOTAL RSS:   2560000\n",
                        "",
                        0.01,
                    )
                if "dumpsys gfxinfo" in joined:
                    return CommandResult(cmd, 0, "---PROFILEDATA---\n---PROFILEDATA---\n", "", 0.01)
                if "logcat" in joined and f"--pid={st['pid']}" in joined:
                    return CommandResult(
                        cmd,
                        0,
                        _render_stock_benchmark_log(
                            int(st["pid"]),  # type: ignore[arg-type]
                            save_name=str(st["save"]),
                            colonists=10,
                            all_pawns=12,  # 2 non-colonist pawns (could be prisoners/visitors/mechs/animals!)
                        ),
                        "",
                        0.01,
                    )
                if "dumpsys activity exit-info" in joined:
                    return CommandResult(
                        cmd,
                        0,
                        f"  ApplicationExitInfo #0:\n"
                        f"    timestamp=2026-12-24 12:05:00.000 pid={st['pid']}\n"
                        f"    process={DEFAULT_TEST_PACKAGE} reason=10 (USER REQUESTED) status=0\n",
                        "",
                        0.01,
                    )
                return None

            policy = SafetyPolicy(authorize_device_writes=True)
            fr = FakeCommandRunner(
                responses=base_props,
                handler=_mixed_pawns_handler,
                installed_apk_bytes=bytes(staged["apk_bytes"]),  # type: ignore[arg-type]
                installed_cert_sha256=str(staged["cert_sha256"]),
            )
            suite = run_benchmark_workflow(
                SafeAdbClient("adb", policy=policy, runner=fr),
                lab_paths=lab_paths,
                policy=policy,
                serial="PHYS_ANIM_01",
                scenario_id="ca002-mixed-pawns",
                scenario_category="normal_operation",
                population_tier=10,
                save_name="ca_lab_t10_mixed",
                save_file=save_file,
                repeats=1,
                warmup_seconds=30.0,
                measurement_seconds=15.0,
                poll_interval_s=0.05,
                repo_root=REPO_ROOT,
                sleep_fn=lambda _s: None,
            )
            self.assertTrue(suite["ok"])
            r1_dir = lab_paths.private_runs_dir / suite["run_id"] / "repeat_01"
            ev = json.loads((r1_dir / "captured_evidence.json").read_text(encoding="utf-8"))
            self.assertEqual(ev["observed_non_colonist_pawns_spawned"], 2)
            self.assertIsNone(ev["observed_animal_count"])

            # Both minimal meta AND caller meta claiming `animal_count: 2` MUST be blocked from public export!
            for meta_payload in (
                {"report_id": "ca002-unmeasured-animals-1"},
                {"report_id": "ca002-unmeasured-animals-2", "animal_count": 2},
            ):
                mp = base / "meta_anim.json"
                mp.write_text(json.dumps(meta_payload), encoding="utf-8")
                exp = redact_private_bundle_to_public_report(
                    private_bundle_dir=r1_dir,
                    metadata_file=mp,
                    output_path=base / "pub" / "blocked_anim.json",
                    repo_root=REPO_ROOT,
                )
                self.assertFalse(exp["ok"])
                self.assertFalse((base / "pub" / "blocked_anim.json").exists())
                self.assertTrue(any("animal_count" in e for e in exp["errors"]))

    def test_non_executing_ecma335_harmony_metadata_official_workshop_layout_and_real_host_java_tools(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)

            # 1. Native PE stub with raw ASCII `"0Harmony HarmonyLib 3.0.4"` appended MUST be rejected!
            spoof_pe_dir = base / "spoof_pe" / "1.7" / "Assemblies"
            spoof_pe_dir.mkdir(parents=True)
            (base / "spoof_pe" / "About").mkdir(parents=True)
            (base / "spoof_pe" / "About" / "About.xml").write_text(
                "<ModMetaData><packageId>brrainz.harmony</packageId></ModMetaData>", encoding="utf-8"
            )
            spoof_pe = spoof_pe_dir / "0Harmony.dll"
            spoof_pe.write_bytes(_build_minimal_pe_dll_bytes(b"0Harmony HarmonyLib 3.0.4"))
            res_spoof_pe = verify_harmony_assembly(spoof_pe)
            self.assertFalse(res_spoof_pe["verified"])
            self.assertTrue(any("ECMA-335" in e for e in res_spoof_pe["errors"]))

            # 2. Managed ECMA-335 Harmony 2.3.3.0 with `"3.0.4"` in trailing bytes MUST be rejected!
            spoof_v2_dir = base / "spoof_v2" / "1.7" / "Assemblies"
            spoof_v2_dir.mkdir(parents=True)
            (base / "spoof_v2" / "About").mkdir(parents=True)
            (base / "spoof_v2" / "About" / "About.xml").write_text(
                "<ModMetaData><packageId>brrainz.harmony</packageId></ModMetaData>", encoding="utf-8"
            )
            spoof_v2 = spoof_v2_dir / "0Harmony.dll"
            spoof_v2.write_bytes(
                _build_minimal_ecma335_assembly_bytes(
                    "0Harmony",
                    version=(2, 3, 3, 0),
                    defined_types=(("HarmonyLib", "Harmony"),),
                    file_version="2.3.3.0",
                    informational_version="2.3.3",
                    trailing_bytes=b"3.0.4",
                )
            )
            res_spoof_v2 = verify_harmony_assembly(spoof_v2)
            self.assertFalse(res_spoof_v2["verified"])

            # 3. Loose `0Harmony.dll` outside official `brrainz.harmony` 1.7 mod layout MUST be rejected!
            loose_dll = base / "loose" / "0Harmony.dll"
            loose_dll.parent.mkdir(parents=True)
            loose_dll.write_bytes(
                _build_minimal_ecma335_assembly_bytes(
                    "0Harmony",
                    version=(3, 0, 4, 0),
                    defined_types=(("HarmonyLib", "Harmony"),),
                    file_version="3.0.4.0",
                    informational_version="3.0.4",
                )
            )
            res_loose = verify_harmony_assembly(loose_dll)
            self.assertFalse(res_loose["verified"])
            self.assertFalse(res_loose["official_source_verified"])

            # 4. Official `brrainz.harmony` Workshop 2009463077 v3.0.4 layout passes ECMA-335 inspection,
            #    while older v3.0.3 Workshop layout is rejected!
            official_304 = _write_valid_harmony_304_dll(base / "ws_304" / "0Harmony.dll", version_text="3.0.4")
            res_304 = verify_harmony_assembly(official_304)
            self.assertTrue(res_304["verified"], msg=f"Unexpected Harmony 3.0.4 errors: {res_304['errors']}")
            self.assertTrue(res_304["official_source_verified"])
            self.assertEqual(res_304["assembly_name"], "0Harmony")
            self.assertEqual(res_304["detected_version"], "3.0.4")

            official_303 = _write_valid_harmony_304_dll(base / "ws_303" / "0Harmony.dll", version_text="3.0.3")
            self.assertFalse(verify_harmony_assembly(official_303)["verified"])

            # 5. Verify `JAVA_HOME` environment propagation to `apksigner` and `keytool`
            fake_jdk = base / "jdk-11.0.14.1+1"
            (fake_jdk / "bin").mkdir(parents=True)
            (fake_jdk / "bin" / ("java.exe" if os.name == "nt" else "java")).write_text("stub", encoding="utf-8")
            fake_kt = fake_jdk / "bin" / ("keytool.exe" if os.name == "nt" else "keytool")
            fake_kt.write_text("stub", encoding="utf-8")
            ks_file = base / "calab.keystore"
            ks_file.write_bytes(b"jks")
            seen_envs: list[dict[str, str] | None] = []

            class _EnvCapturingRunner(FakeCommandRunner):
                def run(self, cmd, *, timeout=30.0, cwd=None, env=None) -> CommandResult:
                    seen_envs.append(env)
                    return CommandResult(list(map(str, cmd)), 0, _format_keytool_sha256("a" * 64), "", 0.01)

            with mock.patch.dict(os.environ, {"PORT17_KS_PASS": "ephemeral-pass", "JAVA_HOME": ""}):
                cert_out = extract_keystore_cert_sha256(
                    ks_file, keytool_binary=fake_kt, jdk_home=fake_jdk, runner=_EnvCapturingRunner()
                )
            self.assertEqual(cert_out, "sha256:" + ("a" * 64))
            self.assertEqual(len(seen_envs), 1)
            assert seen_envs[0] is not None
            self.assertEqual(seen_envs[0]["JAVA_HOME"], str(fake_jdk))
            self.assertIn(str(fake_jdk / "bin"), seen_envs[0]["PATH"])

            # 6. Execute non-executing ECMA-335 reader against genuine installed .NET runtime assembly when present on host
            dotnet_roots = [
                Path(r"C:\Program Files\dotnet\shared\Microsoft.NETCore.App"),
                Path("/usr/share/dotnet/shared/Microsoft.NETCore.App"),
            ]
            for dr in dotnet_roots:
                if dr.is_dir():
                    versions = sorted(p for p in dr.iterdir() if p.is_dir())
                    if versions:
                        real_dll = versions[-1] / "System.Text.Json.dll"
                        if real_dll.is_file():
                            real_meta = read_managed_assembly_metadata(real_dll)
                            self.assertEqual(real_meta["assembly_name"], "System.Text.Json")
                            self.assertGreaterEqual(int(real_meta["major_version"]), 8)
                            self.assertIsNotNone(real_meta["public_key_token"])
                            break

    def test_pinned_roslyn_4_11_layout_and_smoke_mod_fallback_use_tasks_netcore_bincore_csc(self) -> None:
        from tools.device_lab.apk_verify import resolve_pinned_roslyn_csc
        from tools.device_lab.preflight import run_preflight

        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            lab_paths = LabPaths(lab_home=base / "lab")
            deps = lab_paths.deps_dir

            # Erroneous legacy path `tools/net8.0/any/csc.dll` must NOT be accepted
            wrong_csc = deps / "roslyn" / "pkg" / "tools" / "net8.0" / "any" / "csc.dll"
            wrong_csc.parent.mkdir(parents=True, exist_ok=True)
            wrong_csc.write_bytes(b"wrong")
            self.assertIsNone(resolve_pinned_roslyn_csc(deps))

            # Real Microsoft.Net.Compilers.Toolset 4.11.0 / Port17 `host/env.sh` path must resolve
            real_csc = deps / "roslyn" / "pkg" / "tasks" / "netcore" / "bincore" / "csc.dll"
            real_csc.parent.mkdir(parents=True, exist_ok=True)
            real_csc.write_bytes(b"real-csc")
            self.assertEqual(resolve_pinned_roslyn_csc(deps), real_csc)

            rt_dir = deps / "dotnet-android-coreclr" / "runtimes" / "android-arm64" / "lib" / "net10.0"
            rt_dir.mkdir(parents=True, exist_ok=True)
            for dll_name in ("System.Runtime.dll", "System.Private.CoreLib.dll", "System.Collections.dll", "netstandard.dll"):
                (rt_dir / dll_name).write_bytes(b"rt")

            class _RoslynProbeRunner(FakeCommandRunner):
                def __init__(self) -> None:
                    super().__init__({})
                    self.calls: list[list[str]] = []

                def run(self, cmd, *, timeout=30.0, cwd=None, env=None) -> CommandResult:
                    argv = [str(x) for x in cmd]
                    self.calls.append(argv)
                    joined = " ".join(argv)
                    if "--list-runtimes" in argv:
                        return CommandResult(argv, 0, "Microsoft.NETCore.App 8.0.30 [C:\\dotnet]\n", "", 0.01)
                    if "--list-sdks" in argv:
                        return CommandResult(argv, 0, "9.0.317 [C:\\dotnet\\sdk]\n", "", 0.01)
                    if str(real_csc) in argv and "-version" in argv:
                        return CommandResult(argv, 0, "4.11.0-3.24376.4 (5e3a11e2)\n", "", 0.01)
                    if "build" in argv and "ColonyAutonomy.SmokeTest.csproj" in joined:
                        return CommandResult(argv, 1, "", "NETSDK1045: .NET 10 SDK not installed", 0.01)
                    if str(real_csc) in argv and "-nullable:enable" in argv:
                        for arg in argv:
                            if arg.startswith("-out:"):
                                out_p = Path(arg[len("-out:"):])
                                out_p.parent.mkdir(parents=True, exist_ok=True)
                                out_p.write_bytes(b"MZ-smoke-dll")
                        return CommandResult(argv, 0, "", "", 0.01)
                    return CommandResult(argv, 1, "", "not-stubbed", 0.01)

            probe_runner = _RoslynProbeRunner()
            with mock.patch("shutil.which", side_effect=lambda name: "dotnet" if name == "dotnet" else None):
                pf = run_preflight(lab_paths=lab_paths, repo_root=REPO_ROOT, runner=probe_runner)
            smc = pf["toolchains"]["smoke_mod_compiler"]
            self.assertFalse(smc["has_net10_sdk"])
            self.assertTrue(smc["has_pinned_roslyn_4_11"])
            self.assertTrue(smc["has_pinned_net10_runtime_pack"])
            self.assertEqual(smc["roslyn_version"], "4.11.0-3.24376.4 (5e3a11e2)")
            self.assertTrue(smc["ready"])

            rw_dir = base / "rw_stub"
            rw_dir.mkdir()
            (rw_dir / "Assembly-CSharp.dll").write_bytes(b"MZ-rw")
            with mock.patch("shutil.which", side_effect=lambda name: "dotnet" if name == "dotnet" else None):
                stage_res = stage_smoke_test_mod(
                    lab_paths=lab_paths,
                    rimworld_dir=rw_dir,
                    repo_root=REPO_ROOT,
                    dry_run=False,
                    runner=probe_runner,
                )
            self.assertTrue(stage_res["ok"], msg=f"Unexpected stage failure: {stage_res}")
            self.assertTrue(stage_res["mod_built"])
            self.assertTrue(
                any(str(real_csc) in call and "-nullable:enable" in call for call in probe_runner.calls),
                msg=f"Expected Roslyn fallback invocation with real tasks/netcore/bincore/csc.dll: {probe_runner.calls}",
            )


if __name__ == "__main__":
    unittest.main()
