#!/usr/bin/env python3
"""Verify the packed PSP2 player: scene list, texture formats, audio formats, sizes.

Run on the host (UnityPy is a host package, not a Flatpak one):

    python3 tools/ms/verify_player.py

Read-only. Prints a compact report for the evidence trail: which scenes are in the build, the
per-level sizes, every texture's format/dimensions, and every AudioClip's compression/load type.
"""

from __future__ import annotations

import collections
import glob
import os
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

from ms import common as C  # noqa: E402

import UnityPy  # noqa: E402


def _data_dir() -> str:
    return str(C.player_dir() / "Media")


def build_scenes(data: str) -> list[str]:
    """Scene names in build order, read from globalgamemanagers' BuildSettings."""
    env = UnityPy.load(os.path.join(data, "globalgamemanagers"))
    for obj in env.objects:
        if obj.type.name in ("BuildSettings", "PlayerSettings"):
            try:
                settings = obj.read()
            except Exception:
                continue
            scenes = getattr(settings, "scenes", None)
            if scenes:
                return [s.path if hasattr(s, "path") else str(s) for s in scenes]
    return []


def main() -> int:
    data = _data_dir()
    if not os.path.isdir(data):
        print("missing", data)
        return 1
    print("player:", C.player_dir())
    total = sum(
        os.path.getsize(f)
        for f in glob.glob(os.path.join(data, "**", "*"), recursive=True)
        if os.path.isfile(f)
    )
    print(f"Media: {total / 1048576:.1f} MB")

    scenes = build_scenes(data)
    print(f"build scenes ({len(scenes)}):")
    for i, scene in enumerate(scenes):
        print(f"  [{i}] {scene}")

    levels = sorted(
        (p for p in glob.glob(os.path.join(data, "level*")) if os.path.basename(p)[5:].isdigit()),
        key=lambda p: int(os.path.basename(p)[5:]),
    )
    print("levels:", ", ".join(f"{os.path.basename(p)}={os.path.getsize(p) / 1024:.0f}K" for p in levels))

    formats = collections.Counter()
    tex_sizes = collections.Counter()
    big = []
    clips = collections.Counter()
    preload = 0
    loadtypes = collections.Counter()
    for asset_file in sorted(glob.glob(os.path.join(data, "*.assets"))):
        try:
            env = UnityPy.load(asset_file)
        except Exception as e:
            print("skip", os.path.basename(asset_file), e)
            continue
        for obj in env.objects:
            if obj.type.name == "Texture2D":
                try:
                    texture = obj.read()
                except Exception:
                    continue
                formats[str(getattr(texture, "m_TextureFormat", None))] += 1
                width, height = getattr(texture, "m_Width", 0), getattr(texture, "m_Height", 0)
                tex_sizes[max(width, height)] += 1
                if max(width, height) > 512:
                    big.append(f"{getattr(texture, 'm_Name', '?')} {width}x{height}")
            elif obj.type.name == "AudioClip":
                try:
                    clip = obj.read()
                except Exception:
                    continue
                clips[str(getattr(clip, "m_CompressionFormat", None))] += 1
                preload += 1 if getattr(clip, "m_PreloadAudioData", True) else 0
                loadtypes[str(getattr(clip, "m_LoadType", None))] += 1

    print("textures by format:", dict(formats))
    print("textures by max dimension:", dict(tex_sizes))
    if big:
        print("textures > 512:", big[:10])
    print("audio clips by compression:", dict(clips), "preload:", preload, "loadTypes:", dict(loadtypes))

    for self_file in glob.glob(str(C.player_dir() / "*.self")):
        print("self:", os.path.basename(self_file), f"{os.path.getsize(self_file) / 1048576:.1f} MB")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
