"""Shader rules for the `project` stage.

AssetRipper Free exports *dummy* shader bodies (``//DummyShaderTextExporter``): valid HLSL
syntax, but no blend state, no vertex colour and no ShaderLab tags, so every one of them fails
to compile for ``psp2`` and the materials render with the error shader.

Two kinds of shader have to be dealt with differently:

* the three game-specific shaders are authored in ``ms-vita/assets/shaders/``. Their PC vertex and
  fragment math was recovered with AssetRipper 1.3.5 (the last build with shader
  decompilation) plus DXBC disassembly; the current free AssetRipper still emits dummy
  bodies, so these sources stay checked in rather than generated;
* the three ``Legacy Shaders/Particles/*`` stubs are Unity *built-ins* that AssetRipper shadowed
  with dummy copies. In Unity 2018.2 the engine names them ``Particles/*`` (the ``Legacy
  Shaders/`` prefix was dropped), so the fix is to re-point the handful of materials that use
  them at the engine shader and delete the stub.

Everything here is data driven: this module only maps names/IDs, the shader *sources* live in
``ms-vita/assets/shaders/`` and never get hand-edited inside a generated project.
"""

from __future__ import annotations

import re
from pathlib import Path

from . import common as C

# Exported shader asset (relative to the Unity project) -> source file in ms-vita/shaders/.
CUSTOM_SHADER_SOURCES = {
    "Assets/Shader/16bitMonsters_BlendVertexColor.shader": "16bitMonsters_BlendVertexColor.shader",
    "Assets/Shader/16bitMonsters_AdditiveVertexColor.shader": "16bitMonsters_AdditiveVertexColor.shader",
    "Assets/Resources/blendvertexcolor.shader": "tk2d_BlendVertexColor.shader",
}

# Stub GUID -> (name it claims to implement, fileID of the real built-in in 2018.2.19f1).
# fileIDs were read from Editor/Data/Resources/unity_builtin_extra:
#   200 = Particles/Additive
#   203 = Particles/Alpha Blended
#   207 = Particles/Alpha Blended Premultiply
BUILTIN_REPLACEMENTS = {
    "3fbf2dbcc9ea5894ea237559da759b92": ("Legacy Shaders/Particles/Alpha Blended", 203),
    "e406956fadb6d974a93a6b641ac1ce53": ("Legacy Shaders/Particles/Additive", 200),
    "9d00d0f3abcf29241ba2c8e6af229628": ("Legacy Shaders/Particles/Alpha Blended Premultiply", 207),
}

BUILTIN_GUID = "0000000000000000f000000000000000"
DUMMY_MARKER = "DummyShaderTextExporter"

_SHADER_NAME_RE = re.compile(r'^\s*Shader\s+"([^"]+)"', re.MULTILINE)
_STUB_REF_RE = re.compile(
    r"m_Shader: \{fileID: 4800000, guid: (?P<guid>[0-9a-f]{32}), type: 3\}"
)


def _log(msg: str) -> None:
    print(f"[shaders] {msg}")


def _shader_name(text: str) -> str | None:
    m = _SHADER_NAME_RE.search(text)
    return m.group(1) if m else None


def apply(project: Path) -> bool:
    """Install the hand-authored shaders and remove the built-in stubs.

    Runs on the freshly copied project. Preserves every ``.meta`` (and therefore every GUID),
    so scene/prefab/material references keep resolving.
    """
    ok = True
    src_dir = C.repo_root() / "assets" / "shaders"

    # 1. Hand-authored replacements, written over the exported dummy bodies.
    for rel, src_name in CUSTOM_SHADER_SOURCES.items():
        asset = project / rel
        src = src_dir / src_name
        if not src.is_file():
            _log(f"missing shader source {src}")
            ok = False
            continue
        if not asset.is_file():
            _log(f"missing exported shader {rel} — rip is not what we expect")
            ok = False
            continue
        expected = _shader_name(src.read_text()).strip() if _shader_name(src.read_text()) else None
        exported = _shader_name(asset.read_text())
        if expected is None:
            _log(f"{src_name} has no Shader \"name\" line")
            ok = False
            continue
        if exported != expected:
            # The file name is arbitrary but the *shader name* is the asset's identity and
            # what Shader.Find/the materials resolve; a mismatch means the mapping is wrong.
            _log(f"shader name mismatch: {rel} declares {exported!r}, source is {expected!r}")
            ok = False
            continue
        asset.write_text(src.read_text())
        if not (asset.with_suffix(asset.suffix + ".meta")).is_file():
            _log(f"warning: {rel} has no .meta; its GUID will change")
        _log(f"authored {expected} -> {rel}")

    # 2. Re-point materials that used the built-in stubs, then delete the stubs.
    retargeted = {guid: 0 for guid in BUILTIN_REPLACEMENTS}
    for mat in sorted((project / "Assets").rglob("*.mat")):
        text = mat.read_text()
        changed = False
        for m in _STUB_REF_RE.finditer(text):
            guid = m.group("guid")
            if guid not in BUILTIN_REPLACEMENTS:
                continue
            name, file_id = BUILTIN_REPLACEMENTS[guid]
            replacement = f"m_Shader: {{fileID: {file_id}, guid: {BUILTIN_GUID}, type: 0}}"
            text = text.replace(m.group(0), replacement)
            retargeted[guid] += 1
            changed = True
        if changed:
            mat.write_text(text)

    for guid, (name, _file_id) in BUILTIN_REPLACEMENTS.items():
        stubs = [p for p in (project / "Assets").rglob("*.shader")
                 if guid in (p.with_suffix(p.suffix + ".meta")).read_text()]
        for stub in stubs:
            meta = stub.with_suffix(stub.suffix + ".meta")
            if not meta.is_file() or guid not in meta.read_text():
                continue
            stub.unlink()
            meta.unlink()
            _log(f"deleted dummy stub for {name} ({retargeted[guid]} material(s) -> built-in {_file_id})")

    # 3. Nothing dummy may survive: that is the whole exit criterion of this stage.
    leftovers = []
    for shader in sorted((project / "Assets").rglob("*.shader")):
        if DUMMY_MARKER in shader.read_text(errors="replace"):
            leftovers.append(shader.relative_to(project))
    if leftovers:
        for p in leftovers:
            _log(f"dummy shader body still present: {p}")
        ok = False

    # 4. Materials must not reference a GUID that no longer exists.
    live_guids = set()
    for meta in (project / "Assets").rglob("*.shader.meta"):
        live_guids.update(re.findall(r"guid: ([0-9a-f]{32})", meta.read_text()))
    dangling = 0
    for mat in sorted((project / "Assets").rglob("*.mat")):
        for m in _STUB_REF_RE.finditer(mat.read_text()):
            if m.group("guid") not in live_guids:
                dangling += 1
                _log(f"dangling shader reference in {mat.relative_to(project)}: {m.group('guid')}")
    if dangling:
        ok = False

    builtin_mats = sum(
        1 for mat in (project / "Assets").rglob("*.mat")
        if re.search(r"m_Shader: \{fileID: \d+, guid: " + BUILTIN_GUID + r", type: 0\}", mat.read_text())
    )
    _log(f"{len(CUSTOM_SHADER_SOURCES)} custom shaders authored, "
         f"{sum(retargeted.values())} material(s) re-pointed to built-ins, "
         f"{builtin_mats} material(s) use a built-in shader, {len(leftovers)} dummy body/bodies left")
    return ok
