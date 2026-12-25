"""Upstream Port17 lockfile integrity, non-executing ECMA-335 metadata, and game input verification.

Provenance & integrity note (`CA-002-R2` Finding #5 & `CA-002-R3` Host Toolchain Reality):
- File existence, PE/ECMA-335 CLI metadata checks, and SHA-256 digests validate **technical
  build-input compatibility and compiled assembly identity** without executing untrusted binaries.
  They do NOT cryptographically prove legal purchase or ownership.
- `verify_harmony_assembly` parses actual ECMA-335 Partition II CLI metadata tables (`BSJB`
  Metadata Root, `#~` `Assembly`/`TypeDef`/`CustomAttribute` tables, `#Strings`, and `#Blob`) —
  never raw byte substring searching — and verifies official `brrainz.harmony` Workshop/release
  source layout (`About/About.xml` + `1.7/Assemblies/`).
- `verify_rimworld_installation` requires explicit project-owner lawful provenance attestation
  (`provenance_attested=True`) for a verified, legally acquired local RimWorld installation, and
  permanently refuses archive paths (`.zip`, `.7z`, `.rar`, etc.) without extracting or executing them.
"""

from __future__ import annotations

import hashlib
import json
from pathlib import Path
import re
import struct
from typing import Any
import xml.etree.ElementTree as ET

from .command_runner import CommandRunner, SubprocessRunner
from .models import REPO_ROOT

LOCKFILE_REL_PATH = Path("upstream") / "port17.lock.json"

# Complete union of RimWorld 1.7 files read by Port17 v2026.12.05 (`hooks/build.sh`, `host/stage.sh`,
# `windowing/build.sh`, `mobile/build.sh`, `native/build.sh`, and `setup/Setup.cs`).
REQUIRED_RIMWORLD_17_BASE_FILES: tuple[str, ...] = (
    "Version.txt",
    "RimWorld.runtimeconfig.json",
    "RimWorld.deps.json",
    "Assets.zip",
    "Assembly-CSharp.dll",
    "RimWorld.dll",
    "UnityStubs.dll",
    "Waylith.dll",
    "Waylith.UnityCompat.dll",
    "Brutal.Core.Common.dll",
    "Brutal.Core.Numerics.dll",
    "Brutal.ImGui.dll",
    "Brutal.Vulkan.dll",
    "Brutal.Vulkan.Abstractions.dll",
    "Brutal.Vulkan.Vma.dll",
    "System.IO.Hashing.dll",
    "imgui.dll",
)
WINDOWING_ASSEMBLY_NAME = "Waylith.Windowing.dll"
NATIVE_ONLY_RIMWORLD_DLLS: frozenset[str] = frozenset({"imgui.dll"})
REQUIRED_RIMWORLD_DATA_MARKER = Path("Data") / "Core" / "About" / "About.xml"

FORBIDDEN_ARCHIVE_SUFFIXES: tuple[str, ...] = (
    ".zip",
    ".7z",
    ".rar",
    ".tar",
    ".gz",
    ".tgz",
    ".xz",
    ".zst",
    ".iso",
)

FULL_VERSION_LINE_RE = re.compile(r"^(?P<build>[0-9]+\.[0-9]+\.[0-9]+)(?:\s+rev(?P<rev>[0-9]+))?$")
ZIP_LOCAL_HEADER_MAGIC = b"PK\x03\x04"
ECMA335_BSJB_SIGNATURE = 0x424A5342

# ECMA-335 Partition II §24.2.6 coded-index tag bit widths and referenced table IDs.
_CODED_INDEX_SPECS: dict[str, tuple[int, tuple[int | None, ...]]] = {
    "TypeDefOrRef": (2, (0x02, 0x01, 0x1B)),
    "HasConstant": (2, (0x04, 0x08, 0x17)),
    "HasCustomAttribute": (
        5,
        (
            0x06,
            0x04,
            0x01,
            0x02,
            0x08,
            0x09,
            0x0A,
            0x00,
            0x0E,
            0x17,
            0x14,
            0x11,
            0x1A,
            0x1B,
            0x20,
            0x23,
            0x26,
            0x27,
            0x28,
            0x2A,
            0x2C,
            0x2B,
        ),
    ),
    "HasFieldMarshal": (1, (0x04, 0x08)),
    "HasDeclSecurity": (2, (0x02, 0x06, 0x20)),
    "MemberRefParent": (3, (0x02, 0x01, 0x1A, 0x06, 0x1B)),
    "HasSemantics": (1, (0x14, 0x17)),
    "MethodDefOrRef": (1, (0x06, 0x0A)),
    "MemberForwarded": (1, (0x04, 0x06)),
    "Implementation": (2, (0x26, 0x23, 0x27)),
    "CustomAttributeType": (3, (None, None, 0x06, 0x0A, None)),
    "ResolutionScope": (2, (0x00, 0x1A, 0x23, 0x01)),
}


def _version_tuple(raw: str) -> tuple[int, ...]:
    parts: list[int] = []
    for seg in raw.split("."):
        if seg.isdigit():
            parts.append(int(seg))
        else:
            break
    return tuple(parts)


def sha256_file(path: Path) -> str:
    """Compute lowercase hex SHA-256 of a file in streaming chunks."""
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(65536), b""):
            digest.update(chunk)
    return digest.hexdigest()


def load_port17_lock(repo_root: Path = REPO_ROOT) -> dict[str, Any]:
    lock_path = repo_root / LOCKFILE_REL_PATH
    if not lock_path.is_file():
        raise FileNotFoundError(f"Missing pinned upstream lockfile: {LOCKFILE_REL_PATH.as_posix()}")
    data = json.loads(lock_path.read_text(encoding="utf-8"))
    if not isinstance(data, dict):
        raise ValueError("upstream/port17.lock.json must contain a JSON object.")
    return data


def _verify_pe_dll_signature(path: Path) -> tuple[bool, str | None]:
    """Verify minimal PE (`MZ` + `PE\\0\\0`) binary structure without executing code."""
    try:
        data = path.read_bytes()
    except OSError as exc:
        return False, f"Failed reading {path.name}: {exc}"
    if len(data) < 128 or data[:2] != b"MZ":
        return False, f"{path.name} is not a valid PE binary (missing MZ header)."
    (pe_offset,) = struct.unpack_from("<I", data, 0x3C)
    if pe_offset < 0x40 or pe_offset + 4 > len(data) or data[pe_offset : pe_offset + 4] != b"PE\x00\x00":
        return False, f"{path.name} has an invalid PE header signature."
    return True, None


def _read_compressed_uint(buf: bytes, pos: int) -> tuple[int, int]:
    """Decode an ECMA-335 Partition II §23.2 compressed unsigned integer."""
    if pos >= len(buf):
        raise ValueError("Truncated ECMA-335 compressed uint.")
    b0 = buf[pos]
    if (b0 & 0x80) == 0:
        return b0, pos + 1
    if (b0 & 0xC0) == 0x80:
        if pos + 2 > len(buf):
            raise ValueError("Truncated 2-byte ECMA-335 compressed uint.")
        return ((b0 & 0x3F) << 8) | buf[pos + 1], pos + 2
    if (b0 & 0xE0) == 0xC0:
        if pos + 4 > len(buf):
            raise ValueError("Truncated 4-byte ECMA-335 compressed uint.")
        return (
            ((b0 & 0x1F) << 24) | (buf[pos + 1] << 16) | (buf[pos + 2] << 8) | buf[pos + 3],
            pos + 4,
        )
    raise ValueError(f"Invalid ECMA-335 compressed uint lead byte 0x{b0:02x}.")


def _read_heap_string(strings_heap: bytes, idx: int) -> str:
    if idx <= 0 or idx >= len(strings_heap):
        return ""
    end = strings_heap.find(b"\x00", idx)
    raw = strings_heap[idx:] if end == -1 else strings_heap[idx:end]
    return raw.decode("utf-8", errors="replace")


def _read_heap_blob(blob_heap: bytes, idx: int) -> bytes:
    if idx <= 0 or idx >= len(blob_heap):
        return b""
    length, start = _read_compressed_uint(blob_heap, idx)
    if start + length > len(blob_heap):
        raise ValueError("ECMA-335 #Blob entry exceeds heap bounds.")
    return blob_heap[start : start + length]


def _decode_custom_attr_single_string(blob: bytes) -> str | None:
    """Decode ECMA-335 CustomAttribute prolog (`0x0001`) + single `SerString` constructor argument."""
    if len(blob) < 3:
        return None
    (prolog,) = struct.unpack_from("<H", blob, 0)
    if prolog != 0x0001:
        return None
    if blob[2] == 0xFF:
        return None
    try:
        slen, pos = _read_compressed_uint(blob, 2)
    except ValueError:
        return None
    if pos + slen > len(blob):
        return None
    return blob[pos : pos + slen].decode("utf-8", errors="replace")


def read_managed_assembly_metadata(path: Path) -> dict[str, Any]:
    """Non-executing ECMA-335 Partition II CLI metadata reader for `.NET` PE assemblies.

    Reads PE32/PE32+ sections, `IMAGE_COR20_HEADER`, `BSJB` Metadata Root, `#~`/`#-` tables
    (`TypeRef`, `TypeDef`, `MemberRef`, `CustomAttribute`, `Assembly`), `#Strings`, and `#Blob`
    without loading or executing any managed or native code.
    """
    data = path.read_bytes()
    if len(data) < 128 or data[:2] != b"MZ":
        raise ValueError(f"{path.name} is not a valid PE file (missing MZ header).")
    (pe_off,) = struct.unpack_from("<I", data, 0x3C)
    if pe_off < 0x40 or pe_off + 24 > len(data) or data[pe_off : pe_off + 4] != b"PE\x00\x00":
        raise ValueError(f"{path.name} has an invalid PE signature.")

    (
        machine,
        num_sections,
        _timestamp,
        _sym_ptr,
        _num_syms,
        opt_hdr_size,
        _characteristics,
    ) = struct.unpack_from("<HHIIIHH", data, pe_off + 4)

    opt_off = pe_off + 24
    if opt_hdr_size < 96 or opt_off + opt_hdr_size > len(data):
        raise ValueError(f"{path.name} has a truncated PE Optional Header.")

    (opt_magic,) = struct.unpack_from("<H", data, opt_off)
    if opt_magic == 0x010B:  # PE32
        (num_rva_sizes,) = struct.unpack_from("<I", data, opt_off + 92)
        dd_off = opt_off + 96
    elif opt_magic == 0x020B:  # PE32+
        if opt_hdr_size < 112:
            raise ValueError(f"{path.name} has a truncated PE32+ Optional Header.")
        (num_rva_sizes,) = struct.unpack_from("<I", data, opt_off + 108)
        dd_off = opt_off + 112
    else:
        raise ValueError(f"{path.name} has unsupported PE Optional Header magic 0x{opt_magic:04x}.")

    if num_rva_sizes <= 14 or dd_off + 15 * 8 > opt_off + opt_hdr_size:
        raise ValueError(f"{path.name} lacks a CLI COM Descriptor Data Directory (native-only PE binary).")

    cli_rva, cli_size = struct.unpack_from("<II", data, dd_off + 14 * 8)
    if cli_rva == 0 or cli_size < 72:
        raise ValueError(f"{path.name} is a native PE binary without an ECMA-335 CLI header.")

    sec_table_off = opt_off + opt_hdr_size
    if sec_table_off + num_sections * 40 > len(data):
        raise ValueError(f"{path.name} section table exceeds file bounds.")

    sections: list[tuple[int, int, int, int]] = []
    for idx in range(num_sections):
        s_off = sec_table_off + idx * 40
        v_size, v_addr, raw_size, raw_ptr = struct.unpack_from("<IIII", data, s_off + 8)
        sections.append((v_addr, v_size, raw_ptr, raw_size))

    def _rva_to_offset(rva: int, min_bytes: int) -> int:
        for v_addr, v_size, raw_ptr, raw_size in sections:
            span = max(v_size, raw_size)
            if v_addr <= rva < v_addr + span:
                delta = rva - v_addr
                if delta + min_bytes > raw_size or raw_ptr + delta + min_bytes > len(data):
                    raise ValueError(f"{path.name} RVA 0x{rva:x} (+{min_bytes}) exceeds section raw data.")
                return raw_ptr + delta
        raise ValueError(f"{path.name} RVA 0x{rva:x} does not map to any PE section.")

    cli_off = _rva_to_offset(cli_rva, 72)
    meta_rva, meta_size = struct.unpack_from("<II", data, cli_off + 8)
    if meta_rva == 0 or meta_size < 32:
        raise ValueError(f"{path.name} CLI header contains an empty Metadata directory.")

    meta_off = _rva_to_offset(meta_rva, meta_size)
    (bsjb,) = struct.unpack_from("<I", data, meta_off)
    if bsjb != ECMA335_BSJB_SIGNATURE:
        raise ValueError(f"{path.name} CLI Metadata Root lacks BSJB (0x424A5342) signature.")

    _maj, _min, _res, ver_len = struct.unpack_from("<HHII", data, meta_off + 4)
    if ver_len > 256 or meta_off + 16 + ver_len + 4 > meta_off + meta_size:
        raise ValueError(f"{path.name} CLI Metadata Root version string is malformed.")
    runtime_ver = data[meta_off + 16 : meta_off + 16 + ver_len].rstrip(b"\x00").decode("utf-8", errors="replace")
    aligned_ver = (ver_len + 3) & ~3

    pos = meta_off + 16 + aligned_ver
    _flags, stream_count = struct.unpack_from("<HH", data, pos)
    pos += 4

    streams: dict[str, bytes] = {}
    for _ in range(stream_count):
        if pos + 8 > meta_off + meta_size:
            raise ValueError(f"{path.name} CLI stream header truncated.")
        s_rel_off, s_size = struct.unpack_from("<II", data, pos)
        pos += 8
        name_end = data.find(b"\x00", pos, meta_off + meta_size)
        if name_end == -1:
            raise ValueError(f"{path.name} CLI stream header name lacks NUL terminator.")
        s_name = data[pos:name_end].decode("ascii", errors="replace")
        name_len_with_nul = (name_end - pos) + 1
        pos += (name_len_with_nul + 3) & ~3
        if s_rel_off + s_size > meta_size:
            raise ValueError(f"{path.name} CLI stream '{s_name}' exceeds Metadata bounds.")
        streams[s_name] = data[meta_off + s_rel_off : meta_off + s_rel_off + s_size]

    tables_stream_name = "#~" if "#~" in streams else ("#-" if "#-" in streams else None)
    if tables_stream_name is None:
        raise ValueError(f"{path.name} CLI Metadata lacks a #~ or #- metadata tables stream.")

    tbuf = streams[tables_stream_name]
    strings_heap = streams.get("#Strings", b"")
    blob_heap = streams.get("#Blob", b"")
    if len(tbuf) < 24:
        raise ValueError(f"{path.name} CLI {tables_stream_name} stream header is truncated.")

    _t_res, _t_maj, _t_min, heap_sizes, _t_res2, valid_mask, _sorted_mask = struct.unpack_from(
        "<IBBBBQQ", tbuf, 0
    )
    str_sz = 4 if (heap_sizes & 0x01) else 2
    guid_sz = 4 if (heap_sizes & 0x02) else 2
    blob_sz = 4 if (heap_sizes & 0x04) else 2

    t_pos = 24
    row_counts: dict[int, int] = {}
    for tid in range(64):
        if (valid_mask >> tid) & 1:
            if t_pos + 4 > len(tbuf):
                raise ValueError(f"{path.name} CLI row-count array truncated at table 0x{tid:02x}.")
            (cnt,) = struct.unpack_from("<I", tbuf, t_pos)
            row_counts[tid] = cnt
            t_pos += 4

    if row_counts.get(0x20, 0) < 1:
        raise ValueError(f"{path.name} CLI metadata contains no Assembly (0x20) manifest row.")

    def _tbl_sz(tid: int) -> int:
        return 4 if row_counts.get(tid, 0) >= 65536 else 2

    def _coded_sz(spec_name: str) -> int:
        tag_bits, tids = _CODED_INDEX_SPECS[spec_name]
        max_rows = max((row_counts.get(t, 0) for t in tids if t is not None), default=0)
        return 4 if max_rows >= (1 << (16 - tag_bits)) else 2

    def _read_idx(buf: bytes, offset: int, width: int) -> tuple[int, int]:
        if width == 2:
            (v,) = struct.unpack_from("<H", buf, offset)
            return v, offset + 2
        (v,) = struct.unpack_from("<I", buf, offset)
        return v, offset + 4

    # Exact row byte sizes for ECMA-335 tables 0x00 .. 0x20
    row_widths: dict[int, int] = {
        0x00: 2 + str_sz + guid_sz * 3,
        0x01: _coded_sz("ResolutionScope") + str_sz * 2,
        0x02: 4 + str_sz * 2 + _coded_sz("TypeDefOrRef") + _tbl_sz(0x04) + _tbl_sz(0x06),
        0x03: _tbl_sz(0x04),
        0x04: 2 + str_sz + blob_sz,
        0x05: _tbl_sz(0x06),
        0x06: 4 + 2 + 2 + str_sz + blob_sz + _tbl_sz(0x08),
        0x07: _tbl_sz(0x08),
        0x08: 2 + 2 + str_sz,
        0x09: _tbl_sz(0x02) + _coded_sz("TypeDefOrRef"),
        0x0A: _coded_sz("MemberRefParent") + str_sz + blob_sz,
        0x0B: 2 + _coded_sz("HasConstant") + blob_sz,
        0x0C: _coded_sz("HasCustomAttribute") + _coded_sz("CustomAttributeType") + blob_sz,
        0x0D: _coded_sz("HasFieldMarshal") + blob_sz,
        0x0E: 2 + _coded_sz("HasDeclSecurity") + blob_sz,
        0x0F: 2 + 4 + _tbl_sz(0x02),
        0x10: 4 + _tbl_sz(0x04),
        0x11: blob_sz,
        0x12: _tbl_sz(0x02) + _tbl_sz(0x14),
        0x13: _tbl_sz(0x14),
        0x14: 2 + str_sz + _coded_sz("TypeDefOrRef"),
        0x15: _tbl_sz(0x02) + _tbl_sz(0x17),
        0x16: _tbl_sz(0x17),
        0x17: 2 + str_sz + blob_sz,
        0x18: 2 + _tbl_sz(0x06) + _coded_sz("HasSemantics"),
        0x19: _tbl_sz(0x02) + _coded_sz("MethodDefOrRef") * 2,
        0x1A: str_sz,
        0x1B: blob_sz,
        0x1C: 2 + _coded_sz("MemberForwarded") + str_sz + _tbl_sz(0x1A),
        0x1D: 4 + _tbl_sz(0x04),
        0x1E: 8,
        0x1F: 4,
        0x20: 4 + 8 + 4 + blob_sz + str_sz + str_sz,
    }

    table_offsets: dict[int, int] = {}
    cur = t_pos
    for tid in range(0x21):
        cnt = row_counts.get(tid, 0)
        if cnt > 0:
            if tid not in row_widths:
                raise ValueError(f"Unsupported ECMA-335 table 0x{tid:02x} before Assembly table.")
            table_offsets[tid] = cur
            cur += cnt * row_widths[tid]
            if cur > len(tbuf):
                raise ValueError(f"{path.name} CLI table 0x{tid:02x} exceeds metadata stream bounds.")

    # 1. Read Table 0x20 (`Assembly`, row 1)
    asm_off = table_offsets[0x20]
    hash_alg_id, maj, min_v, bld, rev, asm_flags = struct.unpack_from("<IHHHH I", tbuf, asm_off)
    c_off = asm_off + 16
    pub_key_idx, c_off = _read_idx(tbuf, c_off, blob_sz)
    name_idx, c_off = _read_idx(tbuf, c_off, str_sz)
    culture_idx, _ = _read_idx(tbuf, c_off, str_sz)

    assembly_name = _read_heap_string(strings_heap, name_idx)
    culture = _read_heap_string(strings_heap, culture_idx)
    pub_key_bytes = _read_heap_blob(blob_heap, pub_key_idx)
    public_key_token: str | None = None
    if pub_key_bytes:
        sha1_digest = hashlib.sha1(pub_key_bytes).digest()
        public_key_token = sha1_digest[-8:][::-1].hex()

    # 2. Read Table 0x01 (`TypeRef`) -> 1-based list of (namespace, name)
    typerefs: list[tuple[str, str]] = [("", "")]
    if 0x01 in table_offsets:
        tr_off = table_offsets[0x01]
        res_scope_w = _coded_sz("ResolutionScope")
        for _ in range(row_counts[0x01]):
            _, tr_off = _read_idx(tbuf, tr_off, res_scope_w)
            tn_idx, tr_off = _read_idx(tbuf, tr_off, str_sz)
            tns_idx, tr_off = _read_idx(tbuf, tr_off, str_sz)
            typerefs.append((_read_heap_string(strings_heap, tns_idx), _read_heap_string(strings_heap, tn_idx)))

    # 3. Read Table 0x02 (`TypeDef`) -> 1-based list of (namespace, name, method_start)
    typedefs: list[tuple[str, str]] = []
    typedef_methods: list[tuple[int, str, str]] = []
    if 0x02 in table_offsets:
        td_off = table_offsets[0x02]
        tdor_w = _coded_sz("TypeDefOrRef")
        fld_w = _tbl_sz(0x04)
        mth_w = _tbl_sz(0x06)
        for _ in range(row_counts[0x02]):
            td_off += 4  # TypeAttributes
            tn_idx, td_off = _read_idx(tbuf, td_off, str_sz)
            tns_idx, td_off = _read_idx(tbuf, td_off, str_sz)
            _, td_off = _read_idx(tbuf, td_off, tdor_w)
            _, td_off = _read_idx(tbuf, td_off, fld_w)
            m_idx, td_off = _read_idx(tbuf, td_off, mth_w)
            ns_val = _read_heap_string(strings_heap, tns_idx)
            nm_val = _read_heap_string(strings_heap, tn_idx)
            typedefs.append((ns_val, nm_val))
            typedef_methods.append((m_idx, ns_val, nm_val))

    # 4. Read Table 0x0A (`MemberRef`) -> 1-based list of (parent_coded, member_name)
    memberrefs: list[tuple[int, str]] = [(0, "")]
    if 0x0A in table_offsets:
        mr_off = table_offsets[0x0A]
        mrp_w = _coded_sz("MemberRefParent")
        for _ in range(row_counts[0x0A]):
            p_coded, mr_off = _read_idx(tbuf, mr_off, mrp_w)
            mn_idx, mr_off = _read_idx(tbuf, mr_off, str_sz)
            _, mr_off = _read_idx(tbuf, mr_off, blob_sz)
            memberrefs.append((p_coded, _read_heap_string(strings_heap, mn_idx)))

    def _resolve_methoddef_owner(method_row_1based: int) -> tuple[str, str]:
        owner_ns, owner_nm = "", ""
        for m_start, ns_val, nm_val in typedef_methods:
            if m_start <= method_row_1based:
                owner_ns, owner_nm = ns_val, nm_val
            else:
                break
        return owner_ns, owner_nm

    # 5. Read Table 0x0C (`CustomAttribute`) for Assembly (tag 14, row 1) version attributes
    file_version: str | None = None
    informational_version: str | None = None
    if 0x0C in table_offsets:
        ca_off = table_offsets[0x0C]
        hca_w = _coded_sz("HasCustomAttribute")
        cat_w = _coded_sz("CustomAttributeType")
        target_assembly_parent = (1 << 5) | 14  # Row 1 of Table 0x20 (Assembly)
        for _ in range(row_counts[0x0C]):
            parent_coded, ca_off = _read_idx(tbuf, ca_off, hca_w)
            type_coded, ca_off = _read_idx(tbuf, ca_off, cat_w)
            val_blob_idx, ca_off = _read_idx(tbuf, ca_off, blob_sz)
            if parent_coded != target_assembly_parent:
                continue

            cat_tag = type_coded & 0x07
            cat_row = type_coded >> 3
            attr_ns, attr_name = "", ""
            if cat_tag == 3 and 1 <= cat_row < len(memberrefs):  # MemberRef
                mr_parent, _ = memberrefs[cat_row]
                mrp_tag = mr_parent & 0x07
                mrp_row = mr_parent >> 3
                if mrp_tag == 1 and 1 <= mrp_row < len(typerefs):  # TypeRef
                    attr_ns, attr_name = typerefs[mrp_row]
                elif mrp_tag == 0 and 1 <= mrp_row <= len(typedefs):  # TypeDef
                    attr_ns, attr_name = typedefs[mrp_row - 1]
            elif cat_tag == 2 and cat_row >= 1:  # MethodDef
                attr_ns, attr_name = _resolve_methoddef_owner(cat_row)

            if attr_ns == "System.Reflection" and attr_name in (
                "AssemblyFileVersionAttribute",
                "AssemblyInformationalVersionAttribute",
            ):
                val_str = _decode_custom_attr_single_string(_read_heap_blob(blob_heap, val_blob_idx))
                if val_str:
                    if attr_name == "AssemblyFileVersionAttribute":
                        file_version = val_str
                    elif attr_name == "AssemblyInformationalVersionAttribute":
                        informational_version = val_str

    assembly_version = f"{maj}.{min_v}.{bld}.{rev}"
    return {
        "is_managed": True,
        "pe_machine": machine,
        "runtime_metadata_version": runtime_ver,
        "hash_alg_id": hash_alg_id,
        "assembly_flags": asm_flags,
        "assembly_name": assembly_name,
        "assembly_version": assembly_version,
        "major_version": maj,
        "minor_version": min_v,
        "build_number": bld,
        "revision_number": rev,
        "culture": culture,
        "public_key_token": public_key_token,
        "file_version": file_version,
        "informational_version": informational_version,
        "defined_types": typedefs,
    }


def _verify_harmony_official_mod_source(
    harmony_dll: Path,
    *,
    expected_harmony_version: str,
) -> tuple[bool, str | None, bool, list[str]]:
    """Verify official `brrainz.harmony` mod layout (`About/About.xml` + `1.7/Assemblies/`)."""
    errors: list[str] = []
    # Expected official Steam Workshop 2009463077 / pardeike/HarmonyRimWorld structure:
    # `<mod_root>/About/About.xml` (`<packageId>brrainz.harmony</packageId>`)
    # `<mod_root>/1.7/Assemblies/0Harmony.dll`
    parent_asm = harmony_dll.parent
    parent_ver = parent_asm.parent if parent_asm is not None else None
    mod_root = parent_ver.parent if parent_ver is not None else None

    if (
        mod_root is None
        or parent_asm.name.lower() != "assemblies"
        or parent_ver.name != "1.7"
        or not (mod_root / "About" / "About.xml").is_file()
    ):
        errors.append(
            "0Harmony.dll is not located inside an official Harmony 1.7 mod directory "
            "(expected `<workshop_or_release>/1.7/Assemblies/0Harmony.dll` with `../../About/About.xml`)."
        )
        return False, None, False, errors

    about_path = mod_root / "About" / "About.xml"
    try:
        root = ET.fromstring(about_path.read_text(encoding="utf-8", errors="replace"))
        pkg_id = (root.findtext("packageId") or "").strip().lower()
    except ET.ParseError as exc:
        errors.append(f"Harmony mod About/About.xml is malformed XML: {exc}")
        return False, None, False, errors

    if pkg_id != "brrainz.harmony":
        errors.append(
            f"Harmony mod About/About.xml packageId is '{pkg_id}', expected official 'brrainz.harmony'."
        )

    harmony_mod_dll = parent_asm / "HarmonyMod.dll"
    runtime_il_dll = parent_asm / "HarmonyMod.RuntimeIL.dll"
    harmony_mod_ver: str | None = None
    runtime_il_ok = False

    if harmony_mod_dll.is_file() and not harmony_mod_dll.is_symlink():
        try:
            hm_meta = read_managed_assembly_metadata(harmony_mod_dll)
            if hm_meta["assembly_name"] not in ("HarmonyMod", "HarmonyRimWorld"):
                errors.append(
                    f"Sibling HarmonyMod.dll declared unexpected Assembly.Name '{hm_meta['assembly_name']}'."
                )
            else:
                harmony_mod_ver = str(hm_meta["assembly_version"])
                expected_prefix = f"{expected_harmony_version}."
                if not (
                    harmony_mod_ver == expected_harmony_version
                    or harmony_mod_ver.startswith(expected_prefix)
                    or str(hm_meta.get("file_version") or "").startswith(expected_harmony_version)
                    or str(hm_meta.get("informational_version") or "").startswith(expected_harmony_version)
                ):
                    errors.append(
                        f"Official HarmonyMod.dll metadata version '{harmony_mod_ver}' does not match "
                        f"required '{expected_harmony_version}'."
                    )
        except (OSError, ValueError) as exc:
            errors.append(f"Failed reading ECMA-335 metadata of sibling HarmonyMod.dll: {exc}")

    if runtime_il_dll.is_file() and not runtime_il_dll.is_symlink():
        try:
            ril_meta = read_managed_assembly_metadata(runtime_il_dll)
            if ril_meta["assembly_name"] == "HarmonyMod.RuntimeIL":
                runtime_il_ok = True
            else:
                errors.append(
                    f"Sibling HarmonyMod.RuntimeIL.dll declared unexpected Assembly.Name '{ril_meta['assembly_name']}'."
                )
        except (OSError, ValueError) as exc:
            errors.append(f"Failed reading ECMA-335 metadata of sibling HarmonyMod.RuntimeIL.dll: {exc}")

    return len(errors) == 0, harmony_mod_ver, runtime_il_ok, errors


def verify_harmony_assembly(
    harmony_dll: Path | None,
    *,
    expected_harmony_version: str = "3.0.4",
    require_official_source_layout: bool = True,
) -> dict[str, Any]:
    """Verify `0Harmony.dll` using non-executing ECMA-335 CLI metadata and official `brrainz.harmony` layout."""
    errors: list[str] = []
    if harmony_dll is None:
        return {
            "present": False,
            "verified": False,
            "detected_version": None,
            "assembly_name": None,
            "assembly_version": None,
            "file_version": None,
            "informational_version": None,
            "public_key_token": None,
            "official_source_verified": False,
            "sha256": None,
            "errors": [
                "HARMONY_DLL (Workshop 2009463077 1.7/Assemblies/0Harmony.dll) is not configured."
            ],
        }
    if any(harmony_dll.name.lower().endswith(sfx) for sfx in FORBIDDEN_ARCHIVE_SUFFIXES):
        return {
            "present": False,
            "verified": False,
            "detected_version": None,
            "assembly_name": None,
            "assembly_version": None,
            "file_version": None,
            "informational_version": None,
            "public_key_token": None,
            "official_source_verified": False,
            "sha256": None,
            "errors": ["Refused archive file for HARMONY_DLL; provide unpacked 0Harmony.dll from verified Workshop install."],
        }
    if not harmony_dll.is_file() or harmony_dll.is_symlink():
        return {
            "present": False,
            "verified": False,
            "detected_version": None,
            "assembly_name": None,
            "assembly_version": None,
            "file_version": None,
            "informational_version": None,
            "public_key_token": None,
            "official_source_verified": False,
            "sha256": None,
            "errors": ["HARMONY_DLL file does not exist or is a symlink."],
        }
    if harmony_dll.name != "0Harmony.dll":
        errors.append(f"HARMONY_DLL filename must be '0Harmony.dll', got '{harmony_dll.name}'.")

    meta: dict[str, Any] | None = None
    try:
        meta = read_managed_assembly_metadata(harmony_dll)
    except (OSError, ValueError) as exc:
        errors.append(f"0Harmony.dll failed non-executing ECMA-335 CLI metadata inspection: {exc}")

    asm_name: str | None = None
    asm_ver: str | None = None
    file_ver: str | None = None
    info_ver: str | None = None
    pkt: str | None = None
    detected_version: str | None = None
    official_source_verified = False

    if meta is not None:
        asm_name = str(meta["assembly_name"])
        asm_ver = str(meta["assembly_version"])
        file_ver = meta["file_version"]
        info_ver = meta["informational_version"]
        pkt = meta["public_key_token"]
        defined_types: list[tuple[str, str]] = meta["defined_types"]

        if asm_name != "0Harmony":
            errors.append(f"ECMA-335 Assembly.Name is '{asm_name}', expected '0Harmony'.")
        if ("HarmonyLib", "Harmony") not in defined_types:
            errors.append("ECMA-335 TypeDef metadata in 0Harmony.dll does not define 'HarmonyLib.Harmony'.")
        if int(meta["major_version"]) != 3:
            errors.append(
                f"0Harmony.dll ECMA-335 AssemblyVersion is '{asm_ver}' (major {meta['major_version']}); "
                "RimWorld 1.7 / Port17 requires Harmony 3.x."
            )

        src_ok, harmony_mod_ver, runtime_il_ok, src_errors = _verify_harmony_official_mod_source(
            harmony_dll,
            expected_harmony_version=expected_harmony_version,
        )
        if require_official_source_layout:
            official_source_verified = src_ok
            errors.extend(src_errors)
        else:
            official_source_verified = src_ok

        # Version proof from ECMA-335 metadata (never raw file byte grep):
        # Either 0Harmony.dll directly carries 3.0.4 in AssemblyVersion / FileVersion / InformationalVersion,
        # OR official HarmonyRimWorld 3.0.4 packaging pairs 0Harmony.dll (Lib.Harmony 3.0.0-rc.7) with
        # sibling HarmonyMod.dll (AssemblyVersion 3.0.4.0) + HarmonyMod.RuntimeIL.dll.
        expected_prefix = f"{expected_harmony_version}."
        direct_304 = (
            asm_ver == expected_harmony_version
            or asm_ver.startswith(expected_prefix)
            or (file_ver is not None and (file_ver == expected_harmony_version or file_ver.startswith(expected_prefix) or file_ver.startswith(f"{expected_harmony_version}-") or file_ver.startswith(f"{expected_harmony_version}+")))
            or (info_ver is not None and (info_ver == expected_harmony_version or info_ver.startswith(expected_prefix) or info_ver.startswith(f"{expected_harmony_version}-") or info_ver.startswith(f"{expected_harmony_version}+")))
        )
        packaged_304 = (
            expected_harmony_version == "3.0.4"
            and harmony_mod_ver is not None
            and (harmony_mod_ver == "3.0.4" or harmony_mod_ver.startswith("3.0.4."))
            and runtime_il_ok
            and asm_ver.startswith("3.0.")
        )

        if direct_304 or packaged_304:
            detected_version = expected_harmony_version
        else:
            errors.append(
                f"0Harmony.dll ECMA-335 metadata (AssemblyVersion={asm_ver!r}, FileVersion={file_ver!r}, "
                f"InformationalVersion={info_ver!r}, HarmonyMod={harmony_mod_ver!r}, RuntimeIL={runtime_il_ok}) "
                f"did not prove required Harmony release '{expected_harmony_version}'."
            )

    digest = f"sha256:{sha256_file(harmony_dll)}"
    return {
        "present": True,
        "verified": len(errors) == 0,
        "detected_version": detected_version,
        "assembly_name": asm_name,
        "assembly_version": asm_ver,
        "file_version": file_ver,
        "informational_version": info_ver,
        "public_key_token": pkt,
        "official_source_verified": official_source_verified,
        "sha256": digest,
        "errors": errors,
    }


def verify_port17_checkout(
    port17_dir: Path,
    *,
    repo_root: Path = REPO_ROOT,
    allow_local_dirty: bool = False,
    runner: CommandRunner | None = None,
) -> dict[str, Any]:
    """Verify local Port17 checkout against upstream/port17.lock.json."""
    lock = load_port17_lock(repo_root)
    cmd_runner = runner or SubprocessRunner()
    errors: list[str] = []
    warnings: list[str] = []

    expected_commit = str(lock.get("pinned_commit_sha", ""))
    expected_tree = str(lock.get("pinned_tree_sha", ""))
    verified_hashes = lock.get("verified_file_sha256", {})

    if not port17_dir.is_dir():
        return {
            "ok": False,
            "status": "LOCAL_REQUIRED",
            "official_evidence_eligible": False,
            "pinned_commit_sha": expected_commit,
            "actual_commit_sha": None,
            "pinned_tree_sha": expected_tree,
            "actual_tree_sha": None,
            "dirty": None,
            "files_checked": 0,
            "files_matched": 0,
            "mismatched_files": [],
            "missing_files": [],
            "errors": ["Pinned Port17 checkout directory is not present locally."],
            "warnings": [],
        }

    head_res = cmd_runner.run(["git", "-C", str(port17_dir), "rev-parse", "HEAD"], timeout=10.0)
    actual_commit = head_res.stdout.strip() if head_res.returncode == 0 else None
    if head_res.returncode != 0 or not actual_commit:
        errors.append("Failed to resolve Git HEAD commit of Port17 checkout.")
    elif actual_commit != expected_commit:
        errors.append(
            f"Port17 HEAD commit mismatch: got {actual_commit}, expected pinned {expected_commit}."
        )

    tree_res = cmd_runner.run(["git", "-C", str(port17_dir), "rev-parse", "HEAD^{tree}"], timeout=10.0)
    actual_tree = tree_res.stdout.strip() if tree_res.returncode == 0 else None
    if tree_res.returncode != 0 or not actual_tree:
        errors.append("Failed to resolve Git tree SHA of Port17 checkout.")
    elif expected_tree and actual_tree != expected_tree:
        errors.append(
            f"Port17 tree SHA mismatch: got {actual_tree}, expected pinned {expected_tree}."
        )

    status_res = cmd_runner.run(["git", "-C", str(port17_dir), "status", "--porcelain"], timeout=10.0)
    dirty = bool(status_res.stdout.strip()) if status_res.returncode == 0 else True
    if status_res.returncode != 0:
        errors.append("Failed to query git status on Port17 checkout.")
    elif dirty:
        if allow_local_dirty:
            warnings.append(
                "Port17 checkout is dirty (--allow-local-dirty enabled); outputs are NOT eligible for official LOCAL_VERIFIED qualification."
            )
        else:
            errors.append(
                "Port17 checkout has uncommitted modifications or untracked files; clean checkout required unless --allow-local-dirty is set."
            )

    matched = 0
    mismatched: list[str] = []
    missing: list[str] = []
    for rel_path, expected_sha in sorted(verified_hashes.items()):
        target = port17_dir / rel_path
        if not target.is_file():
            missing.append(rel_path)
            continue
        actual_sha = sha256_file(target)
        if actual_sha == expected_sha:
            matched += 1
        else:
            mismatched.append(rel_path)

    if missing:
        errors.append(f"Missing pinned Port17 files ({len(missing)}): {', '.join(missing[:5])}")
    if mismatched:
        errors.append(f"SHA-256 mismatch on pinned Port17 files ({len(mismatched)}): {', '.join(mismatched[:5])}")

    ok = len(errors) == 0
    return {
        "ok": ok,
        "status": "LOCAL_VERIFIED" if ok and not dirty else ("BLOCKED" if not ok else "NOT_TESTED"),
        "official_evidence_eligible": ok and not dirty,
        "pinned_commit_sha": expected_commit,
        "actual_commit_sha": actual_commit,
        "pinned_tree_sha": expected_tree,
        "actual_tree_sha": actual_tree,
        "dirty": dirty,
        "files_checked": len(verified_hashes),
        "files_matched": matched,
        "mismatched_files": mismatched,
        "missing_files": missing,
        "errors": errors,
        "warnings": warnings,
    }


def verify_rimworld_installation(
    rimworld_dir: Path | None,
    harmony_dll: Path | None,
    *,
    repo_root: Path = REPO_ROOT,
    provenance_attested: bool = False,
) -> dict[str, Any]:
    """Validate RimWorld 1.7.5028 build inputs, exact revision, ECMA-335 Harmony 3.0.4 metadata, and owner provenance attestation."""
    lock = load_port17_lock(repo_root)
    supported = lock.get("supported_rimworld_versions", {})
    runtime_target = lock.get("runtime_target", {})
    latest_adapted = str(supported.get("latest_adapted_build", "1.7.5028"))
    official_release_revision = str(supported.get("official_release_revision", latest_adapted)).strip()
    expected_harmony_version = str(runtime_target.get("harmony_version", "3.0.4")).strip()
    requires_windowing_dll = _version_tuple(latest_adapted) >= (1, 7, 5028)

    errors: list[str] = []
    warnings: list[str] = []
    detected_version: str | None = None
    detected_version_full: str | None = None
    version_compatible = False
    input_digests: dict[str, str] = {}

    required_files = list(REQUIRED_RIMWORLD_17_BASE_FILES)
    if requires_windowing_dll:
        required_files.append(WINDOWING_ASSEMBLY_NAME)

    if rimworld_dir is None:
        errors.append("RIMWORLD_DIR is not configured (verified, legally acquired local RimWorld 1.7 directory required).")
    elif any(rimworld_dir.name.lower().endswith(sfx) for sfx in FORBIDDEN_ARCHIVE_SUFFIXES) or rimworld_dir.is_file():
        errors.append(
            "Archive or file path refused for RIMWORLD_DIR: CA Device Lab never extracts, imports, or executes "
            "unverified game archives. Supply a verified, legally acquired local RimWorld 1.7 installation directory."
        )
    elif rimworld_dir.is_symlink() or not rimworld_dir.is_dir():
        errors.append("RIMWORLD_DIR directory does not exist or is a symlink.")
    else:
        missing_files = [
            name
            for name in required_files
            if not (rimworld_dir / name).is_file() or (rimworld_dir / name).is_symlink()
        ]
        if not (rimworld_dir / REQUIRED_RIMWORLD_DATA_MARKER).is_file():
            missing_files.append(REQUIRED_RIMWORLD_DATA_MARKER.as_posix())
        if missing_files:
            errors.append(
                f"RIMWORLD_DIR is missing required Port17 build inputs ({len(missing_files)}): {', '.join(missing_files[:8])}."
            )

        version_file = rimworld_dir / "Version.txt"
        if version_file.is_file() and not version_file.is_symlink():
            non_empty_lines = [
                ln.strip()
                for ln in version_file.read_text(encoding="utf-8", errors="replace").splitlines()
                if ln.strip()
            ]
            if not non_empty_lines:
                errors.append("RIMWORLD_DIR/Version.txt is empty; exact RimWorld version and revision required.")
            else:
                raw_line = non_empty_lines[0]
                detected_version_full = raw_line
                m_ver = FULL_VERSION_LINE_RE.fullmatch(raw_line)
                if not m_ver:
                    detected_version = raw_line
                    errors.append(
                        f"Malformed RimWorld Version.txt '{raw_line}'; expected exact '{official_release_revision}'."
                    )
                else:
                    detected_version = m_ver.group("build")
                    if raw_line != official_release_revision:
                        errors.append(
                            f"Unsupported or unaudited RimWorld build/revision '{raw_line}'; "
                            f"pinned Port17 lockfile requires exact '{official_release_revision}'."
                        )
                    else:
                        version_compatible = True

        for json_name in ("RimWorld.runtimeconfig.json", "RimWorld.deps.json"):
            jpath = rimworld_dir / json_name
            if jpath.is_file() and not jpath.is_symlink():
                try:
                    parsed_j = json.loads(jpath.read_text(encoding="utf-8"))
                    if not isinstance(parsed_j, dict) or not parsed_j:
                        errors.append(f"{json_name} must be a non-empty JSON object.")
                except (OSError, ValueError) as exc:
                    errors.append(f"{json_name} is not valid JSON: {exc}")

        assets_zip = rimworld_dir / "Assets.zip"
        if assets_zip.is_file() and not assets_zip.is_symlink():
            try:
                with assets_zip.open("rb") as fh:
                    magic = fh.read(4)
                if magic != ZIP_LOCAL_HEADER_MAGIC:
                    errors.append("Assets.zip does not have a valid ZIP file header.")
            except OSError as exc:
                errors.append(f"Failed reading Assets.zip header: {exc}")

        for fname in required_files:
            fpath = rimworld_dir / fname
            if fpath.is_file() and not fpath.is_symlink():
                if fname.endswith(".dll"):
                    if fname in NATIVE_ONLY_RIMWORLD_DLLS:
                        pe_ok, pe_err = _verify_pe_dll_signature(fpath)
                        if not pe_ok and pe_err:
                            errors.append(pe_err)
                    else:
                        try:
                            m_meta = read_managed_assembly_metadata(fpath)
                            expected_stem = Path(fname).stem
                            if m_meta["assembly_name"] != expected_stem:
                                errors.append(
                                    f"{fname} ECMA-335 Assembly.Name is '{m_meta['assembly_name']}', expected '{expected_stem}'."
                                )
                        except (OSError, ValueError) as exc:
                            errors.append(f"{fname} failed ECMA-335 managed assembly check: {exc}")
                input_digests[fname] = f"sha256:{sha256_file(fpath)}"

    harmony_check = verify_harmony_assembly(harmony_dll, expected_harmony_version=expected_harmony_version)
    if not harmony_check["verified"]:
        errors.extend(harmony_check["errors"])
    elif harmony_check["sha256"] is not None:
        input_digests["0Harmony.dll"] = harmony_check["sha256"]

    technical_inputs_valid = len(errors) == 0
    if not provenance_attested:
        errors.append(
            "Owner lawful installation provenance attestation is not set (--attest-lawful-local-install required; "
            "file hashes and directory shape verify technical inputs only and never prove lawful provenance)."
        )

    ok = technical_inputs_valid and bool(provenance_attested)
    return {
        "ok": ok,
        "status": "LOCAL_VERIFIED" if ok else "LOCAL_REQUIRED",
        "technical_inputs_valid": technical_inputs_valid,
        "lawful_provenance_attested": bool(provenance_attested),
        "provenance_note": (
            "File presence, ECMA-335 CLI metadata, and SHA-256 digests validate technical build compatibility only; "
            "lawful provenance relies on explicit project-owner verification and attestation."
        ),
        "rimworld_dir_present": bool(rimworld_dir is not None and rimworld_dir.is_dir() and not rimworld_dir.is_symlink()),
        "detected_version": detected_version,
        "detected_version_full": detected_version_full,
        "expected_version_full": official_release_revision,
        "version_compatible": version_compatible,
        "harmony_dll_present": harmony_check["present"],
        "harmony_verified": harmony_check["verified"],
        "harmony_version": harmony_check["detected_version"],
        "harmony_assembly_name": harmony_check["assembly_name"],
        "harmony_assembly_version": harmony_check["assembly_version"],
        "harmony_informational_version": harmony_check["informational_version"],
        "harmony_public_key_token": harmony_check["public_key_token"],
        "harmony_official_source_verified": harmony_check["official_source_verified"],
        "input_digests": input_digests,
        "errors": errors,
        "warnings": warnings,
    }
