#!/bin/bash
# Host-side PSP2 build runner.
#
# MUST run on the host, not inside the agent sandbox: the sandbox reaps its children when the
# agent shell exits, which killed a build mid-flight (and left the staging folder behind, which
# then makes Unity cancel the next build). Start it with tools/build-host.sh, or by hand:
#
#   flatpak-spawn --host bash -lc 'setsid nohup bash .../ms-vita/tools/run-build.sh \
#       > .../artifacts/unity-build-runner.stdout 2>&1 < /dev/null & disown'
#
# Environment:
#   MS_SCRIPTING_BACKEND  IL2CPP (default, supported) or Mono2x (crashes under Wine)
#   MS_LOG_FILE           path for Unity's editor log; unset/empty -> NUL (recommended)
#   MS_SCENE_LIMIT        not read here; it is applied by the `project` stage
set -u

W=${MS_WORKSPACE:-/home/ksymph/Workspace/games/vita/monster_sanctuary}
PROJECT_DIR="$W/work/ms-2018.2.19f1-vita"
OUT_DIR="$W/builds/ms-2018.2.19f1-vita"

export WINEPREFIX="${MS_WINE_PREFIX:-$HOME/.wine-unity2018}"
export WINEDLLOVERRIDES="wldap32=n"
export SCE_PSP2_SDK_DIR='C:\vitasdk\PSVITA\sdk'
export SCE_ROOT_DIR='C:\Program Files (x86)\SCE'
export WINEDEBUG=-all

win() { printf 'Z:%s' "${1//\//\\}"; }

PROJECT="Z:\\home\\ksymph\\Workspace\\games\\vita\\monster_sanctuary\\work\\ms-2018.2.19f1-vita"
OUT="$(win "$OUT_DIR/TempBuild")"
STATUS="$(win "$W/artifacts/unity-build-status.txt")"

# Unity 2018.2 asserts and cancels the build if the previous attempt's staging folder is still
# present: "Assertion failed on expression: '!IsDirectoryCreated(kManagedDllsFolder)'".
rm -rf "$PROJECT_DIR/Temp/StagingArea" "$OUT_DIR"
rm -f "$PROJECT_DIR/Temp/UnityLockfile"

export MS_BUILD_OUTPUT="$OUT"
export MS_BUILD_STATUS="$STATUS"
export MS_SCRIPTING_BACKEND="${MS_SCRIPTING_BACKEND:-IL2CPP}"

# Unity writes one log line per object it reads while packing scenes, with a stack trace.
# That reached 1.3 GB and 5.2 GB on this project and the logging dominated wall time, so the
# editor log is discarded by default and progress comes from MS_BUILD_STATUS instead.
#
# MS_BUILD_LOG_FILTER=1 streams the log through tools/ms/build_log_filter.py instead: phase
# lines (IL2CPP, linking, compressing, errors) are kept, the per-object spam is counted and
# dropped, and the result lands in artifacts/unity-build-filtered.log.
FILTERED_LOG="$W/artifacts/unity-build-filtered.log"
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

echo "$(date +%H:%M:%S) runner-start backend=$MS_SCRIPTING_BACKEND log=$LOG_ARG" \
  >> "$W/artifacts/unity-build-runner.txt"

cd "$WINEPREFIX/drive_c" || exit 1
if [ "$USE_FILTER" = 1 ]; then
  set -o pipefail
  wine "C:\\Unity\\2018.2.19f1\\Editor\\Unity.exe" \
    -batchmode -nographics -quit \
    -accept-apiupdate \
    -buildTarget PSP2 \
    -projectPath "$PROJECT" \
    -executeMethod MSBuild.Build \
    -logFile - 2>&1 | python3 "$W/ms-vita/tools/ms/build_log_filter.py" > "$FILTERED_LOG"
else
  wine "C:\\Unity\\2018.2.19f1\\Editor\\Unity.exe" \
    -batchmode -nographics -quit \
    -accept-apiupdate \
    -buildTarget PSP2 \
    -projectPath "$PROJECT" \
    -executeMethod MSBuild.Build \
    -logFile "$LOG_ARG"
fi
rc=$?

echo "UNITY_RC=$rc" >> "$W/artifacts/unity-build-runner.txt"
exit $rc
