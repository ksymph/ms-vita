#!/bin/bash
# One-command release build: an owned PC game folder -> a distributable VPK.
#
# The script owns the whole chain (preflight -> setup -> rip -> code -> project -> build ->
# package) so a builder does not have to know the stages, env vars or the detached-build rule.
# It NEVER writes inside the game folder and NEVER downloads or installs anything.
#
# Prerequisites (one-time, not redistributable — see docs/setup.md):
#   - an owned copy of Monster Sanctuary 2.2.2.1 (Steam)
#   - AssetRipper 2.0.0 Free in development/tools/AssetRipper (MS_ASSETRIPPER overrides)
#   - a prepared Wine prefix with Unity 2018.2.19f1 + PSP2 module, Sony SDK 3.570 and
#     Publishing Tools in development/wine-prefix (MS_WINE_PREFIX overrides)
#   - ~20 GiB free disk
#
# Usage:
#   ./build-vpk.sh [GAME_DIR] [OUTPUT_VPK]
#   ./build-vpk.sh --reuse-rip            # skip the AssetRipper export if the rip exists
#   ./build-vpk.sh --patch                # also build the release artifacts: a data-free shell
#                                         # VPK and the ownership-gated data patch
set -euo pipefail

REPO="$(cd "$(dirname "$0")" && pwd)"
WS="${MS_WORKSPACE:-$(dirname "$REPO")}"

usage() {
  sed -n '2,20p' "$0" | sed 's/^# \{0,1\}//'
  exit 0
}

GAME=""
OUT=""
REUSE_RIP=0
DRY_RUN=0
PATCH=0
while [ $# -gt 0 ]; do
  case "$1" in
    -h|--help) usage ;;
    --reuse-rip) REUSE_RIP=1; shift ;;
    --dry-run) DRY_RUN=1; shift ;;
    --patch) PATCH=1; shift ;;
    --) shift; GAME="${GAME:-${1:-}}"; [ $# -gt 0 ] && shift; OUT="${OUT:-${1:-}}"; [ $# -gt 0 ] && shift ;;
    -*) echo "unknown option: $1 (try --help)" >&2; exit 2 ;;
    *) if [ -z "$GAME" ]; then GAME="$1"; elif [ -z "$OUT" ]; then OUT="$1"; else echo "too many arguments (try --help)" >&2; exit 2; fi; shift ;;
  esac
done

# Ask common.py for paths so this script has no second copy of the pinned layout.
py() { python3 -c "import sys; sys.path.insert(0, sys.argv[1]); from ms import common as C; print($1)" "$REPO/tools"; }

GAME="${GAME:-${MS_GAME:-$WS/Monster Sanctuary}}"
if [ ! -d "$GAME/Monster Sanctuary_Data" ]; then
  echo "error: not an owned Monster Sanctuary PC folder (no Monster Sanctuary_Data): $GAME" >&2
  echo "       pass the folder as the first argument or set MS_GAME" >&2
  exit 1
fi
GAME="$(cd "$GAME" && pwd)"

CANON="$(py 'C.vpk_path()')"
OUT="${OUT:-$CANON}"
OUT="$(python3 -c 'import os,sys; print(os.path.abspath(sys.argv[1]))' "$OUT")"

# The game folder is read-only input. Refuse layouts that would write into it.
for p in "$OUT" "$(py 'C.work_dir()')" "$(py 'C.builds_dir()')" "$(py 'C.artifacts_dir()')"; do
  case "$(python3 -c 'import os,sys; print(os.path.abspath(sys.argv[1]))' "$p")" in
    "$GAME"|"$GAME"/*) echo "error: generated output would land inside the game folder: $p" >&2; exit 1 ;;
  esac
done
mkdir -p "$(dirname "$OUT")"

export MS_GAME="$GAME"
export MS_WORKSPACE="$WS"
export MS_PROFILE=release            # this script always builds what ships
export MS_SCENE_MODE=all             # the full 524-scene release set
export MS_SCRIPTING_BACKEND=IL2CPP   # the only supported backend

run_stage() {
  echo
  echo "==================== $1 ===================="
  if [ "$DRY_RUN" -eq 1 ]; then echo "[dry-run] python3 $REPO/build.py $*"; return 0; fi
  python3 "$REPO/build.py" "$@"
}

run_stage setup          # idempotent Wine stubs; refuses to create a missing prefix
run_stage preflight      # environment checks that do not need a rip yet
if [ "$REUSE_RIP" -eq 1 ] && [ -d "$(py 'C.rip_project_dir()')" ]; then
  echo "==================== rip (reused) ===================="
else
  run_stage rip
fi
run_stage code           # Cecil IL patches + shims + manifest
run_stage project        # assemble the Unity project, preserve Library/ cache, apply asset rules

ARTIFACTS="$(py 'C.artifacts_dir()')"
STATUS="$ARTIFACTS/unity-build-status.txt"

echo
echo "==================== build (IL2CPP, PSP2) ===================="
if [ "$DRY_RUN" -eq 1 ]; then
  echo "[dry-run] host build via tools/build-host.sh or build.py build"
elif [ -f /.flatpak-info ]; then
  # Agent sandbox: a plain `build.py build` would be reaped with the shell. Start it detached
  # on the host through the wrapper and follow the status file until it finishes.
  "$REPO/tools/build-host.sh"
  DEADLINE=$((SECONDS + 5400))
  LAST=""
  while :; do
    if [ -f "$STATUS" ]; then
      DONE="$(grep -m1 'done exitCode=' "$STATUS" || true)"
      NOW="$(tail -n 1 "$STATUS")"
      if [ "$NOW" != "$LAST" ]; then echo "  $NOW"; LAST="$NOW"; fi
      if [ -n "$DONE" ]; then
        case "$DONE" in
          *"exitCode=0"*) break ;;
          *) echo "error: Unity build failed ($DONE)" >&2; exit 1 ;;
        esac
      fi
    fi
    if [ "$SECONDS" -ge "$DEADLINE" ]; then
      echo "error: build timed out after 90 min; see $STATUS and $ARTIFACTS/unity-build-runner.stdout" >&2
      exit 1
    fi
    sleep 10
  done
else
  python3 "$REPO/build.py" build    # synchronous on a real host
fi

run_stage package
if [ "$PATCH" -eq 1 ]; then
  run_stage patch        # shell VPK + ownership-gated data patch
fi

if [ "$DRY_RUN" -eq 1 ]; then
  echo "[dry-run] VPK would be $CANON (copy to $OUT when different)"
  exit 0
fi
if [ "$OUT" != "$CANON" ]; then
  cp "$CANON" "$OUT"
fi
echo
echo "==================== done ===================="
echo "VPK:    $OUT"
echo "size:   $(stat -c '%s' "$OUT") B"
echo "sha256: $(sha256sum "$OUT" | cut -d' ' -f1)"
echo "manifest: $(py 'C.manifest_path()')"
echo "Install with VitaShell FTP (1337) or vitacompanion (1338); see docs/testing.md."
if [ "$PATCH" -eq 1 ]; then
  echo "shell VPK:    $(py 'C.shell_vpk_path()')"
  echo "all-in-one:   $(py 'C.all_in_one_vpk_path()') (private, not in the release zip)"
  echo "patch bundle: $(py 'C.patch_dir()')"
  echo "release zip:  $(py 'C.release_zip_path()')"
  echo "Hand the release zip to players; see docs/build.md (Distribution)."
fi
