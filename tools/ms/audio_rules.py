"""Audio import rules for the `project` stage.

The rip exports the PC build's 206 Ogg Vorbis clips. The Vita/PSP2 FMOD backend in Unity 2018.2
does not ship a Vorbis decoder, so every `Play` fails with:

    Cannot create FMOD::Sound instance … (Unsupported file or audio format.)

The Vita's native compressed format in Unity 2018.2 is **HEVAG** (ADPCM-class, 3.5x smaller
than PCM), not ATRAC9. ATRAC9 imports successfully but the PSP2 FMOD backend returns
``Error loading file`` at runtime, so the rule uses ``AudioCompressionFormat.HEVAG`` (enum value 5).
A PSP2 platform override written into each ``AudioImporter`` .meta makes the player build transcode
the clip at build time; the editor's default (Vorbis/Standalone) is left untouched.

The override is a dictionary keyed by the integer ``BuildTargetGroup`` value. On Unity 2018.2
``BuildTargetGroup.PSP2 == 18``; this was measured by calling
``AudioImporter.SetOverrideSampleSettings("PSP2", settings)`` in the editor and reading the
resulting .meta (2026-11-14). HEVAG uses Sony's ``vagconv2.dll`` FSBTool plugin, which ships with the PSP2 build module in
``Editor/Data/PlaybackEngines/PSP2Player/Tools/FSBTool/x64/``. If it is missing the import fails
and Unity drops the clip from the player. The serialized shape is:

      platformSettingOverrides:
        18:
          loadType: 1
          sampleRateSetting: 0
          sampleRateOverride: 0
          compressionFormat: 5   # HEVAG
          quality: 0.5           # ignored by HEVAG
          conversionMode: 0

`loadType` is `AudioClipLoadType.CompressedInMemory` (1) for short effects and `Streaming` (2)
for clips above `MS_AUDIO_STREAM_KB` (default 512 KB). Streaming keeps long BGM out of the
resident set; the first device run with everything `CompressedInMemory` hit an FMOD sample
allocation of ~24 MB during `UnityPreload` and ran the 112 MB app heap out of memory.

The rule also sets the importer's top-level `preloadAudioData: 0` on every clip. The rip marks
most clips as preload; on `MainScene` load that tried to preload the whole `sharedassets` audio
set before the game even reached the title screen. Clips now load when the game actually assigns
and plays them.

`quality` is retained in the override for compatibility but is ignored by HEVAG.

The build host treats audio transcoding as the expensive part of a cold import, so the first
`project`/`build` after changing this rule will spend noticeable time re-importing all clips.
Later builds reuse `Library/`.
"""

from __future__ import annotations

import os
import re
from pathlib import Path

from . import common as C

# BuildTargetGroup.PSP2 on Unity 2018.2.19f1 (measured, see module docstring).
PSP2_BUILD_TARGET_GROUP = 18

# AudioCompressionFormat.HEVAG
HEVAG = 5

# AudioClipLoadType.CompressedInMemory / Streaming
COMPRESSED_IN_MEMORY = 1
STREAMING = 2

# AudioImporterSampleSettings.sampleRateSetting = PreserveSampleRate
PRESERVE_SAMPLE_RATE = 0

AUDIO_SUFFIXES = (".ogg", ".wav", ".mp3", ".aiff", ".aif", ".flac")


def _log(msg: str) -> None:
    print(f"[audio] {msg}")


def _hevag_encoder() -> Path:
    return (
        C.wine_prefix() / "drive_c" / C.UNITY_INSTALL_REL / "Editor"
        / "Data" / "PlaybackEngines" / "PSP2Player" / "Tools" / "FSBTool" / "x64" / "vagconv2.dll"
    )


def _quality() -> float:
    try:
        value = float(os.environ.get("MS_AUDIO_QUALITY", "0.5") or "0.5")
    except ValueError:
        return 0.5
    return min(1.0, max(0.0, value))


def _stream_bytes() -> int:
    try:
        kb = int(os.environ.get("MS_AUDIO_STREAM_KB", "512") or 512)
    except ValueError:
        kb = 512
    return max(0, kb) * 1024


def _override_block(quality: float, load_type: int) -> str:
    return (
        "  platformSettingOverrides:\n"
        f"    {PSP2_BUILD_TARGET_GROUP}:\n"
        f"      loadType: {load_type}\n"
        f"      sampleRateSetting: {PRESERVE_SAMPLE_RATE}\n"
        "      sampleRateOverride: 0\n"
        f"      compressionFormat: {HEVAG}\n"
        f"      quality: {quality:g}\n"
        "      conversionMode: 0\n"
    )


def apply(project: Path) -> bool:
    """Write an explicit PSP2 HEVAG override into every AudioImporter .meta."""
    encoder = _hevag_encoder()
    if not encoder.is_file():
        _log(
            f"HEVAG encoder missing: {encoder}\n"
            "[audio] without it Unity drops every AudioClip from the player and the build is silent; "
            "reinstall the PSP2 build module"
        )
        return False

    quality = _quality()
    stream_bytes = _stream_bytes()
    clips = 0
    streaming = 0
    compressed = 0
    skipped = 0
    source_bytes = 0

    for suffix in AUDIO_SUFFIXES:
        for meta in sorted((project / "Assets").rglob(f"*{suffix}.meta")):
            try:
                text = meta.read_text(encoding="utf-8", errors="surrogateescape")
            except OSError as exc:  # pragma: no cover
                _log(f"could not read {meta}: {exc}")
                return False
            if "AudioImporter:" not in text:
                skipped += 1
                continue

            start = text.find("  platformSettingOverrides:")
            end = text.find("  forceToMono:", start)
            if start < 0 or end < 0:
                _log(f"unexpected AudioImporter layout in {meta}; skipping")
                skipped += 1
                continue

            source = Path(str(meta)[: -len(".meta")])
            try:
                size = source.stat().st_size
            except OSError:
                size = 0
            load_type = STREAMING if stream_bytes and size > stream_bytes else COMPRESSED_IN_MEMORY
            if load_type == STREAMING:
                streaming += 1
            else:
                compressed += 1

            # The importer-level preload flag is what made MainScene load the entire audio set
            # before the title screen; force it off and let Play() load the clip on demand.
            text = re.sub(r"(?m)^  preloadAudioData: [01]$", "  preloadAudioData: 0", text)
            text = text[:start] + _override_block(quality, load_type) + text[end:]
            meta.write_text(text, encoding="utf-8", errors="surrogateescape")
            clips += 1
            source_bytes += size

    _log(
        f"PSP2 overrides written for {clips} clip(s): HEVAG, preload off, "
        f"{streaming} streaming > {stream_bytes / 1024:.0f} KB, {compressed} compressed-in-memory, "
        f"{source_bytes / 1e6:.1f} MB source"
        + (f", {skipped} skipped" if skipped else "")
    )
    if clips == 0:
        _log("no AudioImporter .meta files found; the player would ship Vorbis and stay silent")
        return False
    return True
