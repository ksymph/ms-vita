#!/bin/bash
# Host-side PSP2 build runner.
#
# MUST run on the host, not inside the agent sandbox: the sandbox reaps its children when the
# agent shell exits, which killed a build mid-flight (and left the staging folder behind, which
# then makes Unity cancel the next build). Start it with tools/build-host.sh, or by hand:
#
#   flatpak-spawn --host bash -lc 'setsid nohup bash .../ms-vita/tools/run-build.sh \
#       > .../out/host/unity-build-runner.stdout 2>&1 < /dev/null & disown'
#
# Environment:
#   MS_PROFILE            release (default) or dev; dev also asks Unity for a Development build
#   MS_SCRIPTING_BACKEND  IL2CPP (default, supported); Mono AOT crashes under Wine
#   MS_LOG_FILE           path for Unity's editor log; unset/empty -> NUL (recommended)
# Paths come from tools/ms/common.py, so there is one source of truth for the layout.
set -u

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
export MS_WORKSPACE="${MS_WORKSPACE:-$(dirname "$REPO_DIR")}"

resolve() {
  python3 -c "import sys; sys.path.insert(0, '$REPO_DIR/tools'); from ms import common as C; print($1)"
}

PROJECT_DIR="$(resolve 'C.project_dir()')"
OUT_DIR="$(resolve 'C.player_dir()')"
ARTIFACTS="$(resolve 'C.artifacts_dir()')"
STATUS_PATH="$ARTIFACTS/unity-build-status.txt"
mkdir -p "$ARTIFACTS" "$OUT_DIR"

export WINEPREFIX="${MS_WINE_PREFIX:-$(resolve 'C.wine_prefix()')}"
export WINEDLLOVERRIDES="wldap32=n"
export SCE_PSP2_SDK_DIR='C:\vitasdk\PSVITA\sdk'
export SCE_ROOT_DIR='C:\Program Files (x86)\SCE'
export WINEDEBUG=-all

win() { printf 'Z:%s' "${1//\//\\}"; }

PROJECT="$(win "$PROJECT_DIR")"
OUT="$(win "$OUT_DIR/TempBuild")"
STATUS="$(win "$STATUS_PATH")"
UNITY_WIN="$(resolve 'C.UNITY_WIN_PATH')"

# Unity 2018.2 asserts and cancels the build if the previous attempt's staging folder is still
# present: "Assertion failed on expression: '!IsDirectoryCreated(kManagedDllsFolder)'".
rm -rf "$PROJECT_DIR/Temp/StagingArea" "$OUT_DIR"
rm -f "$PROJECT_DIR/Temp/UnityLockfile"

export MS_BUILD_OUTPUT="$OUT"
export MS_BUILD_STATUS="$STATUS"
export MS_PROFILE="${MS_PROFILE:-release}"
export MS_SCRIPTING_BACKEND="${MS_SCRIPTING_BACKEND:-IL2CPP}"

# Unity writes one log line per object it reads while packing scenes, with a stack trace.
# That reached 1.3 GB and 5.2 GB on this project and the logging dominated wall time, so the
# editor log is discarded by default and progress comes from MS_BUILD_STATUS instead.
#
# MS_BUILD_LOG_FILTER=1 streams the log through tools/ms/build_log_filter.py instead: phase
# lines (IL2CPP, linking, compressing, errors) are kept, the per-object spam is counted and
# dropped, and the result lands in out/host/unity-build-filtered.log.
FILTERED_LOG="$ARTIFACTS/unity-build-filtered.log"
if [ -n "${MS_BUILD_LOG_FILTER:-}" ]; then
  LOG_ARG="-"
  USE_FILTER=1
  : > "$FILTERED_LOG"
elif [ -n "${MS_LOG_FILE:-}" ]; then
  LOG_ARG="$(win "$MS_LOG_FILE")"
  USE_FILTER=0
else
  LOG_ARG="NUL"
  USE_FILTER=0
fi

echo "$(date +%H:%M:%S) runner-start profile=$MS_PROFILE backend=$MS_SCRIPTING_BACKEND log=$LOG_ARG" \
  >> "$ARTIFACTS/unity-build-runner.txt"

cd "$WINEPREFIX/drive_c" || exit 1
if [ "$USE_FILTER" = 1 ]; then
  set -o pipefail
  wine "$UNITY_WIN" \
    -batchmode -nographics -quit \
    -accept-apiupdate \
    -buildTarget PSP2 \
    -projectPath "$PROJECT" \
    -executeMethod MSBuild.Build \
    -logFile - 2>&1 | python3 "$REPO_DIR/tools/ms/build_log_filter.py" > "$FILTERED_LOG"
else
  wine "$UNITY_WIN" \
    -batchmode -nographics -quit \
    -accept-apiupdate \
    -buildTarget PSP2 \
    -projectPath "$PROJECT" \
    -executeMethod MSBuild.Build \
    -logFile "$LOG_ARG"
fi
rc=$?

echo "UNITY_RC=$rc" >> "$ARTIFACTS/unity-build-runner.txt"
exit $rc
