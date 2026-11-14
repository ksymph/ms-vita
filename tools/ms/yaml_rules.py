"""Asset-text rules for the `project` stage.

Unity's YAML reader treats `` #`` (space, hash) as the start of a comment inside an *unquoted*
scalar, and AssetRipper writes such scalars unquoted when the source string happens to contain a
hash. The text is then silently truncated on import, which can corrupt data rather than merely
cosmetic text.

This was not theoretical: ``Assets/GameObject/WorldData.prefab`` holds the game's whole
localisation table, and the entry ``Key: Monster Journal #`` (a distinct key from
``Monster Journal``) was imported as ``Monster Journal``. ``WorldData.BuildLocaDictionary()``
fills a ``Dictionary<string, LocaDataEntry>`` with ``Add``, so the duplicate threw
``ArgumentException`` inside ``GameController.Awake()``; Unity then skips that behaviour's
``Start()``, which is the one that re-loads ``MainMenu`` additively. The player sat in
``MainScene`` with a black screen and a 60 fps heartbeat (device log, 2026-11-13).

The rule is deliberately mechanical: quote any unquoted scalar value that contains `` #``.
Nothing else in the export is touched, and the pass is idempotent.
"""

from __future__ import annotations

import re
from pathlib import Path

# `  Key: value`, `  - Key: value`, `  m_Name: value` … but not `  - {fileID: …}`.
_SCALAR_RE = re.compile(r"^(?P<prefix>\s*(?:- )?[A-Za-z0-9_]+: )(?P<value>.+)$")

_SCANNED_SUFFIXES = (".prefab", ".unity", ".asset")


def _log(msg: str) -> None:
    print(f"[yaml] {msg}")


def _needs_quoting(value: str) -> bool:
    if value[:1] in ('"', "'"):
        return False
    return " #" in value


def _quote(value: str) -> str:
    escaped = value.replace("\\", "\\\\").replace('"', '\\"')
    return f'"{escaped}"'


def fix_plain_scalars_with_hash(project: Path, *, fix: bool = True) -> bool:
    """Quote unquoted scalars containing `` #`` so Unity does not truncate them.

    Returns False when a scan-only pass (``fix=False``) still finds such values, so the stage can
    fail loudly instead of shipping silently corrupted text.
    """
    fixed_files = 0
    fixed_lines = 0
    remaining: list[str] = []
    parsed = 0

    for path in sorted((project / "Assets").rglob("*")):
        if not path.is_file() or path.suffix not in _SCANNED_SUFFIXES:
            continue
        parsed += 1
        try:
            text = path.read_text(encoding="utf-8", errors="surrogateescape")
        except OSError as exc:  # pragma: no cover - unreadable asset
            _log(f"could not read {path}: {exc}")
            return False

        lines = text.splitlines(keepends=True)
        changed = 0
        for i, line in enumerate(lines):
            body = line.rstrip("\r\n")
            ending = line[len(body):]
            m = _SCALAR_RE.match(body)
            if not m or not _needs_quoting(m.group("value")):
                continue
            if fix:
                lines[i] = m.group("prefix") + _quote(m.group("value")) + ending
                changed += 1
            else:
                remaining.append(f"{path.relative_to(project)}:{i + 1}: {m.group('value')[:60]}")

        if changed:
            path.write_text("".join(lines), encoding="utf-8", errors="surrogateescape")
            fixed_files += 1
            fixed_lines += changed

    if fix:
        _log(f"quoted {fixed_lines} scalar(s) containing ' #' in {fixed_files} file(s) "
             f"({parsed} asset text file(s) scanned)")
        # Verify: a fresh pass must find nothing left to quote.
        return fix_plain_scalars_with_hash(project, fix=False)

    if remaining:
        _log(f"{len(remaining)} unquoted ' #' scalar(s) remain; Unity would truncate them:")
        for line in remaining[:10]:
            _log(f"  {line}")
        return False
    return True
