"""Unit, dry-run, safety-guard, and CA-002-R1 regression tests for CA Device Lab (`tools/device_lab/`)."""

from __future__ import annotations

from collections.abc import Callable
import contextlib
import hashlib
import io
import json
from pathlib import Path
import shlex
import socket
import struct
import sys
import tempfile
import threading
import unittest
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
    extract_apk_manifest_package,
    extract_apk_signing_cert_sha256s,
    verify_apk_before_install,
)
from tools.device_lab.builder import PORT17_BUILD_STEPS, build_port17_test_apk, stage_smoke_test_mod
from tools.device_lab.cli import main as cli_main
from tools.device_lab.command_runner import SubprocessRunner
from tools.device_lab.integrity import sha256_file, verify_port17_checkout, verify_rimworld_installation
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
    parse_perf_log_lines,
    parse_scene_set_events,
    parse_smoke_mod_markers,
    parse_startup_ms,
)
from tools.device_lab.redactor import (
    build_baseline_benchmark_report,
    hash_bundle_directory,
    redact_text,
)
from tools.device_lab.runner import (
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

    # RES_XML_START_ELEMENT_TYPE (0x0102): 16-byte ResXMLTree_node header + 20-byte attrExt + 20-byte attribute
    elem_header_size = 16
    elem_chunk_size = 16 + 20 + 20
    no_entry = 0xFFFFFFFF
    elem_node = struct.pack("<HHIII", 0x0102, elem_header_size, elem_chunk_size, 1, no_entry)
    elem_ext = struct.pack(
        "<IIHHHHHH",
        no_entry,  # ns
        0,  # name -> "manifest"
        20,  # attributeStart
        20,  # attributeSize
        1,  # attributeCount
        0,
        0,
        0,
    )
    attr_pkg = struct.pack(
        "<IIIHBBI",
        no_entry,  # ns
        1,  # name -> "package"
        2,  # rawValue -> package_name
        8,  # Res_value.size
        0,  # res0
        0x03,  # TYPE_STRING
        2,  # data -> package_name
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
) -> tuple[bytes, str | None]:
    """Create an in-memory ZIP APK with binary AXML `AndroidManifest.xml` and optional APK Sig Block v2/v3."""
    axml = _encode_minimal_axml_manifest(package_name)
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w", compression=zipfile.ZIP_STORED) as zf:
        zf.writestr("AndroidManifest.xml", axml)
        zf.writestr("classes.dex", b"dex\n035\x00" + b"\x00" * 32)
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
        # Valid ASN.1 DER SEQUENCE tag 0x30 + short length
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


class FakeCommandRunner:
    """Deterministic stub CommandRunner with safe remote symlink/realpath defaults and optional callback."""

    def __init__(
        self,
        responses: dict[str, CommandResult] | None = None,
        handler: Callable[[list[str]], CommandResult | None] | None = None,
    ) -> None:
        self.responses = responses or {}
        self.handler = handler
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
        # Default Android shell `test -L <path>` -> 1 (not a symlink)
        if len(cmd_list) >= 4 and cmd_list[-4:-1] == ["shell", "test", "-L"]:
            return CommandResult(command=cmd_list, returncode=1, stdout="", stderr="", duration_s=0.01)
        # Default Android shell `realpath -m <quoted_path>` -> canonical storage path
        if len(cmd_list) >= 4 and cmd_list[-4:-1] == ["shell", "realpath", "-m"]:
            unquoted = cmd_list[-1].strip("'")
            canonical = unquoted.replace("/sdcard/", "/storage/emulated/0/", 1)
            return CommandResult(command=cmd_list, returncode=0, stdout=f"{canonical}\n", stderr="", duration_s=0.01)
        return CommandResult(command=cmd_list, returncode=0, stdout="", stderr="", duration_s=0.01)


def _physical_device_adb_responses(serial: str = "PHYS_ARM64_01") -> dict[str, CommandResult]:
    """Standard read-only ADB property responses for a verified physical ARM64 Android device."""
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
        "shell date": CommandResult([], 0, "2026-12-24 12:00:00.000\n", "", 0.01),
    }


SAMPLE_PERF_LOG_PID_4200 = """\
12-24 12:00:05.100   999  1001 I port17  : [mobile] perf: 12.0 fps, 45 tps (Normal), frame median 83.0 ms, 99% 120.0, longest 180; main 99% on cpu7 at 1800/3200, render 50% on cpu6 at 1800/2800, process 210%; gc 9/2/1 pause 45 ms, alloc 40.0 MB/s, gen0 at last gc 30.00 MB, promoted 8.00 MB; frames=30 schedule=2 wait 0.0ms batches 8; scene 1 for 40.0 s
12-24 12:00:14.800  4200  4215 I port17  : [mobile] main menu 14.8 s after the runtime started
12-24 12:00:15.000  4200  4215 I port17  : [CA-SmokeTest] loaded version=0.1.0 runtime=10.0.12 rimworld=1.7.4998
12-24 12:00:18.000  4200  4215 I port17  : [mobile] perf: loading the saved game ca_lab_baseline_10p
12-24 12:00:22.000  4200  4215 I port17  : [CA-SmokeTest] game_finalize_init program=Playing
12-24 12:00:22.100  4200  4215 I port17  : [mobile] perf: scene set (map 250x250, 12 pawns spawned, 10 colonists, speed Superfast)
12-24 12:00:37.100  4200  4215 I port17  : [mobile] perf: 58.2 fps, 345 tps (Superfast), frame median 16.8 ms, 99% 21.4, longest 28; main 82% on cpu7 at 2800/3200, render 34% on cpu6 at 2400/2800, process 165%; gc 3/0/0 pause 6 ms, alloc 14.2 MB/s, gen0 at last gc 24.50 MB, promoted 1.10 MB; frames=60 schedule=0 wait 1.2ms batches 8; scene 1 for 15.0 s
12-24 12:00:57.100  4200  4215 I port17  : [mobile] perf: 59.4 fps, 358 tps (Superfast), frame median 16.6 ms, 99% 19.2, longest 24; main 84% on cpu7 at 2900/3200, render 32% on cpu6 at 2400/2800, process 162%; gc 4/1/0 pause 9 ms, alloc 12.8 MB/s, gen0 at last gc 28.00 MB, promoted 0.90 MB; frames=60 schedule=0 wait 1.1ms batches 8; scene 1 for 35.0 s
12-24 12:01:02.100  4200  4215 I port17  : [mobile] perf: 59.8 fps, 360 tps (Superfast), frame median 16.5 ms, 99% 18.8, longest 22; main 83% on cpu7 at 2900/3200, render 31% on cpu6 at 2400/2800, process 160%; gc 5/0/0 pause 8 ms, alloc 12.4 MB/s, gen0 at last gc 27.50 MB, promoted 0.85 MB; frames=60 schedule=0 wait 1.0ms batches 8; scene 1 for 40.0 s
12-24 12:01:07.100  4200  4215 I port17  : [mobile] perf: 59.6 fps, 359 tps (Superfast), frame median 16.7 ms, 99% 19.5, longest 25; main 85% on cpu7 at 2900/3200, render 33% on cpu6 at 2400/2800, process 164%; gc 4/0/1 pause 11 ms, alloc 13.0 MB/s, gen0 at last gc 28.10 MB, promoted 0.95 MB; frames=60 schedule=0 wait 1.1ms batches 8; scene 1 for 45.0 s
12-24 12:03:50.100  4200  4215 I port17  : [mobile] perf: 41.0 fps, 210 tps (Superfast), frame median 24.4 ms, 99% 40.0, longest 65; main 95% on cpu7 at 2100/3200, render 40% on cpu6 at 2000/2800, process 190%; gc 8/1/1 pause 22 ms, alloc 18.0 MB/s, gen0 at last gc 30.00 MB, promoted 2.50 MB; frames=60 schedule=0 wait 0.2ms batches 8; scene 1 for 210.0 s
"""


class TestApkIdentityHashAndSigningVerification(unittest.TestCase):
    """CA-002-R1 Finding #1: Pre-installation APK package ID, digest, and lab signing identity."""

    def test_valid_lab_apk_manifest_digest_and_v2_cert_passes_before_install(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            apk_bytes, cert_sha = _build_synthetic_apk_bytes(DEFAULT_TEST_PACKAGE)
            assert cert_sha is not None
            apk_file = base / "calab.apk"
            apk_file.write_bytes(apk_bytes)
            apk_sha = f"sha256:{sha256_file(apk_file)}"

            manifest_file = base / "com.local.waylith.port.calab-build-manifest.json"
            manifest_file.write_text(
                json.dumps(
                    {
                        "test_package": DEFAULT_TEST_PACKAGE,
                        "apk_sha256": apk_sha,
                        "signing_cert_sha256": cert_sha,
                    }
                ),
                encoding="utf-8",
            )

            self.assertEqual(extract_apk_manifest_package(apk_file), DEFAULT_TEST_PACKAGE)
            self.assertEqual(extract_apk_signing_cert_sha256s(apk_file), [cert_sha])

            fake = FakeCommandRunner({"install -r": CommandResult(["adb"], 0, "Success\n", "", 0.05)})
            adb = SafeAdbClient("adb", policy=SafetyPolicy(authorize_device_writes=True), runner=fake)
            res = adb.install_test_apk("PHYS_DEV_01", apk_file, DEFAULT_TEST_PACKAGE, build_manifest_path=manifest_file)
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
                # Zero `adb install` calls must ever reach the device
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
            # Missing provenance -> PermissionError
            with self.assertRaises(PermissionError):
                adb.install_test_apk("PHYS_DEV_01", apk_file, DEFAULT_TEST_PACKAGE)
            # Wrong SHA-256 -> PermissionError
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
                )

            # v2 vs v3 certificate disagreement inside APK Signing Block must also fail closed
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

            # Failing apksigner exit code -> rejected
            bad_sig_runner = FakeCommandRunner(
                {"verify --print-certs": CommandResult(["apksigner"], 1, "", "DOES NOT VERIFY", 0.02)}
            )
            with self.assertRaises(PermissionError):
                verify_apk_before_install(
                    apk_file,
                    expected_package_id=DEFAULT_TEST_PACKAGE,
                    expected_apk_sha256=apk_sha,
                    trusted_signing_cert_sha256=cert_sha,
                    apksigner_binary=fake_apksigner,
                    runner=bad_sig_runner,
                )

            # Mismatched aapt2 package output -> rejected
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
                    runner=bad_aapt_runner,
                )

            # Matching aapt2 + apksigner -> passes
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
                require_apksigner=True,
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

        # select_device blocks empty, unauthorized, multi-device without --serial, and emulator serials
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

        # Emulator property (`ro.kernel.qemu=1`) or missing RAM/ABI must set is_physical_device=False and fail validation
        emu_props = _physical_device_adb_responses("FAKE_QEMU_1")
        emu_props["getprop ro.kernel.qemu"] = CommandResult([], 0, "1\n", "", 0.01)
        emu_profile = SafeAdbClient("adb", runner=FakeCommandRunner(emu_props)).discover_device_profile("FAKE_QEMU_1")
        self.assertFalse(emu_profile.is_physical_device)
        self.assertTrue(len(validate_physical_device_profile(emu_profile)) > 0)

        # Default DeviceProfile has is_physical_device=False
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

        # Valid owned temporary files and `ca_lab_*.rws` saves pass normalization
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

        # Readonly log files can be pulled, NEVER removed or overwritten
        log_path = f"{base_prefix}/logs/stderr.txt"
        normalize_and_validate_remote_path(log_path, DEFAULT_TEST_PACKAGE, purpose="pull")
        with self.assertRaises(PermissionError):
            normalize_and_validate_remote_path(log_path, DEFAULT_TEST_PACKAGE, purpose="remove")
        with self.assertRaises(PermissionError):
            normalize_and_validate_remote_path(log_path, DEFAULT_TEST_PACKAGE, purpose="push")

        # Verify `remove_isolated_file` executes `rm -f -- <quoted_path>` (never `rm -rf`)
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

        # Case 1: `test -L` returns 0 (file is a symlink) -> PermissionError
        symlink_adb = SafeAdbClient(
            "adb",
            policy=SafetyPolicy(authorize_device_writes=True),
            runner=FakeCommandRunner({"shell test -L": CommandResult([], 0, "", "", 0.01)}),
        )
        with self.assertRaises(PermissionError):
            symlink_adb.remove_isolated_file("SER1", target, DEFAULT_TEST_PACKAGE)

        # Case 2: parent symlink resolves via `realpath -m` into protected personal package -> PermissionError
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

        # Case 3: `realpath -m` returns empty stdout -> fails closed with PermissionError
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
            # Pre-existing unrelated forward on tcp:18765 must NOT be overwritten or removed!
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

            # Owned forward uses `--no-rebind`, persists ownership, and can be removed by a fresh client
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

            # Fresh client recovers ownership from `owned_forwards.json` and removes it cleanly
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

        # Empty `dumpsys thermalservice` or `dumpsys battery` parses to None and fails closed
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
        # Stricter thresholds within ceilings ARE permitted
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

        # AgentSession.close() must still remove owned adb forward even if removing `agent.txt` fails!
        active_fwd = ["SER1 tcp:18766 tcp:18766"]

        def _partial_fail_handler(cmd: list[str]) -> CommandResult | None:
            joined = " ".join(cmd)
            if "forward --list" in joined:
                # Empty before forward_loopback_port, populated after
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
            save_file = base / "ca_lab_tier10.rws"
            save_file.write_text("<?xml version='1.0'?><savegame><meta/></savegame>", encoding="utf-8")

            base_props = _physical_device_adb_responses("PHYS_THERM_01")
            # Thermal sequence: cool start (31.0 C) -> warm mid-run peak (39.6 C) -> broken thermalservice ("") -> cool end
            thermal_seq = [
                ("Current Status: 0\n", "  USB powered: true\n  temperature: 310\n"),
                ("Current Status: 1\n", "  USB powered: true\n  temperature: 396\n"),
                ("", "  USB powered: true\n  temperature: 380\n"),  # sensor dropout mid-run!
                ("Current Status: 0\n", "  USB powered: true\n  temperature: 350\n"),
            ]
            t_idx = {"i": 0}

            def _mid_run_dropout_handler(cmd: list[str]) -> CommandResult | None:
                joined = " ".join(cmd)
                if "dumpsys thermalservice" in joined:
                    cur = thermal_seq[min(t_idx["i"], len(thermal_seq) - 1)][0]
                    return CommandResult(cmd, 0, cur, "", 0.01)
                if "dumpsys battery" in joined:
                    cur = thermal_seq[min(t_idx["i"], len(thermal_seq) - 1)][1]
                    t_idx["i"] += 1
                    return CommandResult(cmd, 0, cur, "", 0.01)
                if "shell pidof" in joined:
                    return CommandResult(cmd, 0, "5501\n", "", 0.01)
                return None

            runner = FakeCommandRunner(responses=base_props, handler=_mid_run_dropout_handler)
            policy = SafetyPolicy(authorize_device_writes=True)
            adb = SafeAdbClient("adb", policy=policy, runner=runner)
            res = run_benchmark_workflow(
                adb,
                lab_paths=lab_paths,
                policy=policy,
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

            # Now test operator KeyboardInterrupt cancellation mid-run -> still stops process and cleans up!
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
                if "shell pidof" in joined:
                    return CommandResult(cmd, 0, "5502\n", "", 0.01)
                return None

            cancel_adb = SafeAdbClient(
                "adb",
                policy=policy,
                runner=FakeCommandRunner(responses=base_props, handler=_cancel_handler),
            )
            res_cancel = run_benchmark_workflow(
                cancel_adb,
                lab_paths=lab_paths,
                policy=policy,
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
    """CA-002-R1 Finding #3: Truthful stock vs smoke-mod configuration, pre-launch RPC, and save/load round-trip."""

    def test_smoke_workflow_separates_missing_local_prerequisites_and_never_claims_verified_from_ping_alone(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            lab_paths = LabPaths(lab_home=base / "lab")
            policy = SafetyPolicy(authorize_device_writes=True)
            adb = SafeAdbClient("adb", policy=policy, runner=FakeCommandRunner(_physical_device_adb_responses()))

            # Missing seed save & missing compiled smoke mod DLL -> LOCAL_REQUIRED with per-substep ledger
            missing_res = run_smoke_workflow(
                adb,
                lab_paths=lab_paths,
                policy=policy,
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
                    lab_paths.ensure_dirs()
                    seed_save = base / "ca_lab_smoke_seed.rws"
                    seed_save.write_text("<?xml version='1.0'?><savegame><meta/></savegame>", encoding="utf-8")

                    if with_smoke_mod:
                        mod_dir = lab_paths.staging_dir / "mods" / "ColonyAutonomy.SmokeTest"
                        (mod_dir / "About").mkdir(parents=True)
                        (mod_dir / "1.7" / "Assemblies").mkdir(parents=True)
                        (mod_dir / "About" / "About.xml").write_text("<ModMetaData/>", encoding="utf-8")
                        (mod_dir / "1.7" / "Assemblies" / "ColonyAutonomy.SmokeTest.dll").write_bytes(b"MZ-smoke-dll")

                    # Bind an ephemeral local TCP server simulating `PortMobile.Agent` on the forwarded port
                    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
                    srv.bind(("127.0.0.1", 0))
                    port = srv.getsockname()[1]
                    srv.listen(16)
                    srv.settimeout(0.2)

                    sim_state = {
                        "launched": False,
                        "agent_staged_before_launch": False,
                        "perftest_staged_before_launch": False,
                        "expected_token": "",
                        "program": "Entry",
                        "saved_names": set(),
                        "modsconfig_pushed": "",
                        "stop_server": False,
                    }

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
                                if not raw:
                                    continue
                                if not sim_state["launched"]:
                                    # Before MainActivity launch, adb forward closes immediately
                                    continue
                                req = json.loads(raw)
                                if req.get("token") != sim_state["expected_token"]:
                                    resp = {"ok": False, "error": "unauthorized token"}
                                elif req["cmd"] == "ping":
                                    resp = {"ok": True, "program": sim_state["program"], "loading": False, "frame": 120}
                                elif req["cmd"] == "state":
                                    resp = {
                                        "ok": True,
                                        "program": sim_state["program"],
                                        "map": {"sizeX": 250, "sizeZ": 250} if sim_state["program"] == "Playing" else None,
                                    }
                                elif req["cmd"] == "speed":
                                    resp = {"ok": True, "speed": "Paused"}
                                elif req["cmd"] == "save":
                                    sname = req["args"]["name"]
                                    sim_state["saved_names"].add(sname)
                                    resp = {"ok": True, "saved": sname}
                                else:
                                    resp = {"ok": False, "error": "unknown cmd"}
                                conn.sendall((json.dumps(resp) + "\n").encode("utf-8"))

                    srv_thread = threading.Thread(target=_agent_server, daemon=True)
                    srv_thread.start()

                    base_props = _physical_device_adb_responses("PHYS_SMOKE_01")
                    active_forwards: list[str] = []
                    run_pid = 7102

                    def _smoke_adb_handler(cmd: list[str]) -> CommandResult | None:
                        joined = " ".join(cmd)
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
                        if len(cmd) >= 5 and cmd[3] == "push":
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
                                if "load=" in txt:
                                    sim_state["program"] = "Playing"
                                elif "menu=1" in txt:
                                    sim_state["program"] = "Entry"
                            return CommandResult(cmd, 0, "1 file pushed\n", "", 0.01)
                        if "am start -n" in joined:
                            sim_state["launched"] = True
                            sim_state["program"] = "Entry"
                            return CommandResult(cmd, 0, "Starting: Intent\n", "", 0.01)
                        if "am force-stop" in joined:
                            sim_state["launched"] = False
                            return CommandResult(cmd, 0, "", "", 0.01)
                        if "shell pidof" in joined:
                            return CommandResult(cmd, 0, f"{run_pid}\n" if sim_state["launched"] else "", "", 0.01)
                        if len(cmd) >= 5 and cmd[3] == "pull":
                            remote_src = cmd[4]
                            local_dst = Path(cmd[5])
                            if remote_src.endswith(".rws") and any(
                                remote_src.endswith(f"/{n}.rws") for n in sim_state["saved_names"]
                            ):
                                local_dst.write_text(
                                    "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<savegame><meta><gameVersion>1.7.4998 rev312</gameVersion></meta></savegame>\n",
                                    encoding="utf-8",
                                )
                                return CommandResult(cmd, 0, "1 file pulled\n", "", 0.01)
                            if remote_src.endswith("/logs/stderr.txt"):
                                local_dst.write_text("", encoding="utf-8")
                                return CommandResult(cmd, 0, "1 file pulled\n", "", 0.01)
                            return CommandResult(cmd, 1, "", "remote object does not exist", 0.01)
                        if f"--pid={run_pid}" in joined and "logcat" in joined:
                            lines = [
                                f"12-24 12:00:12.400  {run_pid}  7120 I port17  : [mobile] main menu 12.4 s after the runtime started",
                            ]
                            if with_smoke_mod or inject_contaminating_marker:
                                lines.extend(
                                    [
                                        f"12-24 12:00:11.000  {run_pid}  7120 I port17  : [CA-SmokeTest] loaded version=0.1.0 runtime=10.0.12 rimworld=1.7.4998",
                                        f"12-24 12:00:20.000  {run_pid}  7120 I port17  : [CA-SmokeTest] game_finalize_init program=Playing",
                                        f"12-24 12:00:32.000  {run_pid}  7120 I port17  : [CA-SmokeTest] game_finalize_init program=Playing",
                                    ]
                                )
                            return CommandResult(cmd, 0, "\n".join(lines) + "\n", "", 0.01)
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
                        adb = SafeAdbClient(
                            "adb",
                            policy=policy,
                            runner=FakeCommandRunner(responses=base_props, handler=_smoke_adb_handler),
                            owned_forwards_file=lab_paths.owned_forwards_file,
                        )
                        smoke_res = run_smoke_workflow(
                            adb,
                            lab_paths=lab_paths,
                            policy=policy,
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
                        if with_smoke_mod:
                            self.assertIn("thisisnotflag.colonyautonomy.smoketest", sim_state["modsconfig_pushed"])
                            self.assertGreaterEqual(smoke_res["smoke_mod_markers"]["game_finalize_init_count"], 2)
                        else:
                            self.assertNotIn("thisisnotflag.colonyautonomy.smoketest", sim_state["modsconfig_pushed"])
                            self.assertFalse(smoke_res["smoke_mod_markers"]["mod_loaded"])


class TestBenchmarkDataIntegrityAndRedactedExport(unittest.TestCase):
    """CA-002-R1 Finding #4: Multi-repeat cooldown, live meminfo, PID scoping, honest stats, exit-info, and bound redaction."""

    def test_multi_repeat_benchmark_cooldown_settings_live_meminfo_and_pid_scoped_logs(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            lab_paths = LabPaths(lab_home=base / "lab")
            save_file = base / "ca_lab_baseline_10p.rws"
            save_file.write_text("<?xml version='1.0'?><savegame><meta/></savegame>", encoding="utf-8")

            apk_sha = "sha256:" + ("c" * 64)
            base_props = _physical_device_adb_responses("PHYS_BENCH_01")

            state = {
                "launch_idx": 0,
                "running": False,
                "current_pid": 0,
                "cooldown_polls_remaining": 0,
                "mid_run_poll": 0,
                "meminfo_captured_while_running_count": 0,
                "mobile_pushes": [],
                "perftest_pushes": [],
            }

            def _bench_handler(cmd: list[str]) -> CommandResult | None:
                joined = " ".join(cmd)
                if "dumpsys thermalservice" in joined:
                    return CommandResult(cmd, 0, "Current Status: 0\n", "", 0.01)
                if "dumpsys battery" in joined:
                    if not state["running"] and state["cooldown_polls_remaining"] > 0:
                        state["cooldown_polls_remaining"] -= 1
                        # Still cooling down from previous repeat (36.2 C > 34.0 C start envelope)
                        return CommandResult(cmd, 0, "  USB powered: true\n  temperature: 362\n  Charge counter: 4000000\n", "", 0.01)
                    if state["running"]:
                        state["mid_run_poll"] += 1
                        temp_tenths = 394 if state["mid_run_poll"] % 2 == 1 else 360
                        return CommandResult(
                            cmd, 0, f"  USB powered: true\n  temperature: {temp_tenths}\n  Charge counter: 4000000\n", "", 0.01
                        )
                    return CommandResult(cmd, 0, "  USB powered: true\n  temperature: 325\n  Charge counter: 4000000\n", "", 0.01)
                if len(cmd) >= 5 and cmd[3] == "push":
                    src, dst = Path(cmd[4]), cmd[5]
                    if dst.endswith("/game/mobile.txt"):
                        state["mobile_pushes"].append(src.read_text(encoding="utf-8"))
                    elif dst.endswith("/game/perftest.txt"):
                        state["perftest_pushes"].append(src.read_text(encoding="utf-8"))
                    return CommandResult(cmd, 0, "1 file pushed\n", "", 0.01)
                if "am start -n" in joined:
                    state["launch_idx"] += 1
                    state["current_pid"] = 4100 + state["launch_idx"]
                    state["running"] = True
                    state["mid_run_poll"] = 0
                    return CommandResult(cmd, 0, "Starting: Intent\n", "", 0.01)
                if "am force-stop" in joined:
                    if state["running"]:
                        # Next repeat will need 2 cooldown polls before entering <= 34 C envelope
                        state["cooldown_polls_remaining"] = 2
                    state["running"] = False
                    return CommandResult(cmd, 0, "", "", 0.01)
                if "shell pidof" in joined:
                    return CommandResult(
                        cmd, 0, f"{state['current_pid']}\n" if state["running"] else "", "", 0.01
                    )
                if "dumpsys meminfo" in joined:
                    assert state["running"], "meminfo MUST be queried BEFORE force-stop while process is running!"
                    state["meminfo_captured_while_running_count"] += 1
                    pid = state["current_pid"]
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
                    return CommandResult(cmd, 0, "---PROFILEDATA---\nFlags,IntendedVsync,Vsync\n---PROFILEDATA---\n", "", 0.01)
                if "logcat" in joined and f"--pid={state['current_pid']}" in joined:
                    pid = state["current_pid"]
                    log_txt = SAMPLE_PERF_LOG_PID_4200.replace(" 4200 ", f" {pid} ")
                    return CommandResult(cmd, 0, log_txt, "", 0.01)
                if len(cmd) >= 5 and cmd[3] == "pull":
                    remote_src, local_dst = cmd[4], Path(cmd[5])
                    if remote_src.endswith("/Config/Prefs.xml"):
                        local_dst.write_text(
                            "<PrefsData><uiScale>1.0</uiScale><plantWindSway>true</plantWindSway></PrefsData>",
                            encoding="utf-8",
                        )
                        return CommandResult(cmd, 0, "1 file pulled\n", "", 0.01)
                    if remote_src.endswith("/logs/stderr.txt"):
                        local_dst.write_text("", encoding="utf-8")
                        return CommandResult(cmd, 0, "1 file pulled\n", "", 0.01)
                    return CommandResult(cmd, 1, "", "does not exist", 0.01)
                if "dumpsys activity exit-info" in joined:
                    pid = state["current_pid"]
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
            adb = SafeAdbClient("adb", policy=policy, runner=FakeCommandRunner(responses=base_props, handler=_bench_handler))
            suite = run_benchmark_workflow(
                adb,
                lab_paths=lab_paths,
                policy=policy,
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
                artifact_sha256=apk_sha,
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
            self.assertEqual(len(state["mobile_pushes"]), 3)
            self.assertTrue(all("frameRate=60" in m and "schedule=0" in m for m in state["mobile_pushes"]))
            self.assertTrue(all("load ca_lab_baseline_10p" in p and "speed 3" in p for p in state["perftest_pushes"]))

            # Verify mid-run peak (39.4 C > start 32.5 C & end 36.0 C), live PSS (2000 MiB), and stale PID 999 exclusion
            t1 = suite["trials"][0]
            self.assertEqual(t1["thermal_peak_celsius"], 39.4)
            self.assertEqual(t1["meminfo"]["android_pss_mib"], 2000.0)
            self.assertTrue(t1["meminfo"]["captured_while_running"])
            # Samples at 15.0s (<30s warmup) and 210.0s (>30+15+3s upper bound) and PID 999 (30 fps) excluded!
            self.assertEqual(t1["perf_summary"]["samples_steady_state"], 3)
            self.assertEqual(t1["perf_summary"]["observed_fps_caps"], [60])

            # Export repeat_01 private bundle through `redact_private_bundle_to_public_report`
            repeat1_bundle = lab_paths.private_runs_dir / suite["run_id"] / "repeat_01"
            meta = {
                "report_id": "ca002-verified-trial1-10p",
                "generated_at_utc": "2026-12-24T12:10:00Z",
                "verification_status": "LOCAL_VERIFIED",
                "package_id": DEFAULT_TEST_PACKAGE,
                "artifact_sha256": apk_sha,
                "upstream_commit": "26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac",
                "ca_commit": "7089ee93330e0ba158f8316df9bedfcbf992def8",
                "rimworld_version": "1.7.4998",
                "dotnet_runtime_version": "10.0.12",
                "active_dlcs": [],
                "active_mods": [],
                "scenario_id": "ca002-normal-10p",
                "scenario_category": "normal_operation",
                "population_tier": 10,
                "pawn_count": 10,
                "animal_count": 2,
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
                "save_corruption_count": 0,
                "save_roundtrip_verified": True,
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
            # Multi-interval stock PortMobile.Perf leaves pooled p50/p99 null while keeping exact global max (25.0 ms)
            self.assertIsNone(emitted["metrics"]["frame_time_ms"]["p50"])
            self.assertIsNone(emitted["metrics"]["frame_time_ms"]["p99"])
            self.assertEqual(emitted["metrics"]["frame_time_ms"]["max"], 25.0)
            self.assertIn("5s-interval PortMobile.Perf frame summary", emitted["variance_and_limitations"]["notes"])

            # Mismatched caller metadata (e.g., lying about pawn_count or target_fps_cap or graphics) MUST be rejected!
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
            save_file = base / "ca_lab_fail.rws"
            save_file.write_text("<?xml version='1.0'?><savegame/>", encoding="utf-8")
            base_props = _physical_device_adb_responses("PHYS_FAIL_01")
            policy = SafetyPolicy(authorize_device_writes=True)

            # 1. Failed `am start` launch -> BLOCKED
            fail_launch_props = dict(base_props)
            fail_launch_props["am start -n"] = CommandResult([], 1, "Error: Activity class does not exist\n", "", 0.01)
            fail_launch_props["dumpsys thermalservice"] = CommandResult([], 0, "Current Status: 0\n", "", 0.01)
            fail_launch_props["dumpsys battery"] = CommandResult([], 0, "  USB powered: true\n  temperature: 300\n", "", 0.01)
            adb_launch_fail = SafeAdbClient("adb", policy=policy, runner=FakeCommandRunner(fail_launch_props))
            res_launch = run_benchmark_workflow(
                adb_launch_fail,
                lab_paths=lab_paths,
                policy=policy,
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

            # 2. Early process exit mid-run -> early_exit_detected=True, BLOCKED, and aborted export rejected
            pid_calls = {"n": 0}

            def _early_exit_handler(cmd: list[str]) -> CommandResult | None:
                joined = " ".join(cmd)
                if "dumpsys thermalservice" in joined:
                    return CommandResult(cmd, 0, "Current Status: 0\n", "", 0.01)
                if "dumpsys battery" in joined:
                    return CommandResult(cmd, 0, "  USB powered: true\n  temperature: 305\n", "", 0.01)
                if "shell pidof" in joined:
                    pid_calls["n"] += 1
                    # Alive on launch check (#1), then vanishes (#2+)
                    return CommandResult(cmd, 0, "8801\n" if pid_calls["n"] == 1 else "", "", 0.01)
                return None

            adb_early = SafeAdbClient(
                "adb", policy=policy, runner=FakeCommandRunner(responses=base_props, handler=_early_exit_handler)
            )
            res_early = run_benchmark_workflow(
                adb_early,
                lab_paths=lab_paths,
                policy=policy,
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

            # Attempt to export that aborted repeat_01 bundle as LOCAL_VERIFIED -> MUST fail closed!
            aborted_bundle = lab_paths.private_runs_dir / res_early["run_id"] / "repeat_01"
            meta_file = base / "aborted_meta.json"
            meta_file.write_text(
                json.dumps(
                    {
                        "report_id": "ca002-aborted-attempt",
                        "verification_status": "LOCAL_VERIFIED",
                        "package_id": DEFAULT_TEST_PACKAGE,
                        "artifact_sha256": "sha256:" + ("d" * 64),
                        "upstream_commit": "26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac",
                        "ca_commit": "7089ee93330e0ba158f8316df9bedfcbf992def8",
                        "rimworld_version": "1.7.4998",
                        "scenario_id": "ca002-early-exit",
                        "scenario_category": "normal_operation",
                        "population_tier": 3,
                        "pawn_count": 3,
                        "map_size": "250x250",
                        "save_id_hash": res_early["save_id_hash"],
                        "graphics_settings": {
                            "render_resolution_px": "2400x1080",
                            "ui_scale": 1.0,
                            "plant_wind_sway": True,
                            "texture_compression_astc": False,
                            "camera_zoom_tier": "middle",
                        },
                    }
                ),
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

            # 3. Post-stop `read_meminfo` (when `pidof` is empty) returns `captured_while_running=False` and `None` PSS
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
        # PID 999 line excluded; 5 lines remain for PID 4200 (15.0s, 35.0s, 40.0s, 45.0s, 210.0s)
        self.assertEqual(len(samples), 5)

        agg_multi = aggregate_steady_state_samples(samples, warmup_seconds=30.0, measurement_seconds=15.0)
        # Only 35.0s, 40.0s, 45.0s fall inside [30.0, 48.0]; 15.0s (<30) and 210.0s (>48) are excluded!
        self.assertEqual(agg_multi["samples_steady_state"], 3)
        self.assertIsNone(agg_multi["frame_time_ms"]["p50"])
        self.assertIsNone(agg_multi["frame_time_ms"]["p95"])
        self.assertIsNone(agg_multi["frame_time_ms"]["p99"])
        self.assertEqual(agg_multi["frame_time_ms"]["max"], 25.0)
        self.assertEqual(agg_multi["interval_frame_time_summary_ms"]["interval_count"], 3)
        self.assertEqual(agg_multi["interval_frame_time_summary_ms"]["median_of_interval_p50_ms"], 16.6)
        self.assertEqual(agg_multi["interval_frame_time_summary_ms"]["median_of_interval_p99_ms"], 19.2)

        # Single-interval window preserves exact single-window p50 & p99
        agg_single = aggregate_steady_state_samples(samples[:2], warmup_seconds=30.0, measurement_seconds=10.0)
        self.assertEqual(agg_single["samples_steady_state"], 1)
        self.assertEqual(agg_single["frame_time_ms"]["p50"], 16.6)
        self.assertEqual(agg_single["frame_time_ms"]["p99"], 19.2)
        self.assertEqual(agg_single["frame_time_ms"]["max"], 24.0)

    def test_parse_exit_info_real_android_blocks_pid_scoping_and_unknown_output_fail_closed(self) -> None:
        for unknown_out in ("", "Unknown command: exit-info\n", "Random OEM garbage without blocks\n", "ApplicationExitInfo #0: foo=bar\n", "ApplicationExitInfo #0: reason=TOTALLY_MADE_UP_REASON\n"):
            res = parse_exit_info(unknown_out, DEFAULT_TEST_PACKAGE)
            self.assertFalse(res.verified, msg=f"Should fail closed for {unknown_out!r}")
            self.assertIsNone(res.crash_count)
            self.assertIsNone(res.anr_count)

        aosp_dump = (
            f"Activity managerowsky exit info:\n"
            f"  ApplicationExitInfo #0:\n"
            f"    timestamp=2026-12-24 14:22:10.123 pid=6200 realUid=10311\n"
            f"    process={DEFAULT_TEST_PACKAGE} reason=10 (USER REQUESTED) subreason=0 status=0\n"
            f"  ApplicationExitInfo #1:\n"
            f"    timestamp=2026-12-23 08:10:00.000 pid=5100 realUid=10311\n"
            f"    process={DEFAULT_TEST_PACKAGE} reason=5 (CRASH NATIVE) subreason=0 status=11\n"
        )
        # Scoped to current run PID 6200 -> 0 crashes, ignores yesterday's PID 5100
        clean_6200 = parse_exit_info(aosp_dump, DEFAULT_TEST_PACKAGE, target_pid=6200)
        self.assertTrue(clean_6200.verified)
        self.assertEqual(clean_6200.crash_count, 0)
        self.assertEqual(clean_6200.anr_count, 0)

        # Scoped to PID 5100 -> detects native crash!
        crash_5100 = parse_exit_info(aosp_dump, DEFAULT_TEST_PACKAGE, target_pid=5100)
        self.assertTrue(crash_5100.verified)
        self.assertEqual(crash_5100.crash_count, 1)
        self.assertEqual(crash_5100.native_crash_count, 1)

        # Scoped to unseen PID 9999 -> fails closed (verified=False, None counts)
        unmatched = parse_exit_info(aosp_dump, DEFAULT_TEST_PACKAGE, target_pid=9999)
        self.assertFalse(unmatched.verified)
        self.assertIsNone(unmatched.crash_count)

    def test_redactor_rejects_missing_ram_fake_fallbacks_unbacked_metadata_and_aborted_exports(self) -> None:
        # Privacy text redaction still strips usernames, serials, tokens, IPs, MACs, SteamIDs, saves
        synthetic_tok = "gh" + "p_" + ("a1b2c3d4" * 5)
        raw_sensitive = (
            r"Path C:\Users\alice\RimWorld\MyColony.rws serial=ZX998877 "
            f"ip=192.168.1.42 mac=AA:BB:CC:DD:EE:FF token={synthetic_tok} "
            "steam=76561198012345678"
        )
        redacted = redact_text(raw_sensitive, serials=["ZX998877"])
        for leak in ("alice", "ZX998877", "192.168.1.42", "AA:BB:CC:DD:EE:FF", synthetic_tok[:8], "76561198012345678", "MyColony.rws"):
            self.assertNotIn(leak, redacted)

        # DeviceProfile with `ram_mib=None` MUST raise ValueError (never silently substitute 4096 MiB!)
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
                upstream_commit="26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac",
                ca_commit="7089ee93330e0ba158f8316df9bedfcbf992def8",
                rimworld_version="1.7.4998",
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

        # Unbacked bundle missing `captured_evidence.json` MUST be rejected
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
            harmony = base / "0Harmony.dll"
            harmony.write_bytes(b"placeholder-harmony")

            # Unverified archive file path as RIMWORLD_DIR MUST be refused without extraction/execution
            unverified_zip = base / "RimWorld_1.7.5028_rev893.zip"
            unverified_zip.write_bytes(b"PK\x03\x04unverified")
            res_zip = verify_rimworld_installation(unverified_zip, harmony, repo_root=REPO_ROOT)
            self.assertFalse(res_zip["ok"])
            self.assertTrue(any("never extracts or executes unverified game archives" in e for e in res_zip["errors"]))

            rw16 = base / "rw16"
            rw16.mkdir()
            (rw16 / "Version.txt").write_text("1.6.4400 rev100\n", encoding="utf-8")
            for f in ("Assembly-CSharp.dll", "Waylith.dll", "UnityStubs.dll"):
                (rw16 / f).write_bytes(b"placeholder-unit-test")

            res16 = verify_rimworld_installation(rw16, harmony, repo_root=REPO_ROOT)
            self.assertFalse(res16["ok"])
            self.assertEqual(res16["status"], "LOCAL_REQUIRED")

            # Pre-1.7.5028 installation without Waylith.Windowing.dll is flagged at compile time for v2026.12.05
            rw_old17 = base / "rw4998"
            rw_old17.mkdir()
            (rw_old17 / "Version.txt").write_text("1.7.4998 rev312\n", encoding="utf-8")
            for f in ("Assembly-CSharp.dll", "Waylith.dll", "UnityStubs.dll"):
                (rw_old17 / f).write_bytes(b"placeholder-unit-test")
            res_old17 = verify_rimworld_installation(rw_old17, harmony, repo_root=REPO_ROOT)
            self.assertFalse(res_old17["ok"])
            self.assertTrue(any("Waylith.Windowing.dll" in e for e in res_old17["errors"]))

            # Verified local RimWorld 1.7.5028 rev893 directory with Waylith.Windowing.dll passes
            rw5028 = base / "rw5028"
            rw5028.mkdir()
            (rw5028 / "Version.txt").write_text("1.7.5028 rev893\n", encoding="utf-8")
            for f in ("Assembly-CSharp.dll", "Waylith.dll", "UnityStubs.dll", "Waylith.Windowing.dll"):
                (rw5028 / f).write_bytes(b"placeholder-unit-test")

            res5028 = verify_rimworld_installation(rw5028, harmony, repo_root=REPO_ROOT)
            self.assertTrue(res5028["ok"], msg=f"Unexpected errors: {res5028['errors']}")
            self.assertEqual(res5028["detected_version"], "1.7.5028")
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
                # Refusing protected personal package, third-party package, or relaxed thermal ceiling exits non-zero (2)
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
                # Refusing non-lab save name in benchmark exits 2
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
        self.assertTrue(parse_smoke_mod_markers(SAMPLE_PERF_LOG_PID_4200, expected_pid=4200)["mod_loaded"])


if __name__ == "__main__":
    unittest.main()
