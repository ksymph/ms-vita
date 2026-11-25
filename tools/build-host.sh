#!/bin/bash
# Start a detached PSP2 build on the host and return immediately.
#
# Use this from the agent sandbox. `flatpak-spawn` children are reaped when the agent's shell
# exits, so a build must be detached with setsid to survive. Watch it with:
#
#   tail -f out/host/unity-build-status.txt
#
# Usage:
#   tools/build-host.sh                      # release profile
#   MS_PROFILE=dev tools/build-host.sh       # dev profile: full log + perf ring, Development build
#   MS_LOG_FILE=.../unity-build.log tools/build-host.sh   # full editor log (GBs!)
set -eu

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
export MS_WORKSPACE="${MS_WORKSPACE:-$(dirname "$REPO_DIR")}"

resolve() {
  python3 -c "import sys; sys.path.insert(0, '$REPO_DIR/tools'); from ms import common as C; print($1)"
}

ARTIFACTS="$(resolve 'C.artifacts_dir()')"
STATUS="$ARTIFACTS/unity-build-status.txt"
STDOUT="$ARTIFACTS/unity-build-runner.stdout"
mkdir -p "$ARTIFACTS"
rm -f "$STATUS"

flatpak-spawn --host bash -lc "
  cd '$MS_WORKSPACE'
  setsid nohup env \
    MS_WORKSPACE='$MS_WORKSPACE' \
    MS_PROFILE='${MS_PROFILE:-release}' \
    MS_SCRIPTING_BACKEND='${MS_SCRIPTING_BACKEND:-IL2CPP}' \
    MS_LOG_FILE='${MS_LOG_FILE:-}' \
    MS_BUILD_LOG_FILTER='${MS_BUILD_LOG_FILTER:-}' \
    ${MS_WORK:+MS_WORK='$MS_WORK'} \
    ${MS_BUILDS:+MS_BUILDS='$MS_BUILDS'} \
    ${MS_ARTIFACTS:+MS_ARTIFACTS='$MS_ARTIFACTS'} \
    ${MS_WINE_PREFIX:+MS_WINE_PREFIX='$MS_WINE_PREFIX'} \
    ${MS_TARGET:+MS_TARGET='$MS_TARGET'} \
    ${MS_DEV_PLAYER:+MS_DEV_PLAYER='$MS_DEV_PLAYER'} \
    bash '$REPO_DIR/tools/run-build.sh' > '$STDOUT' 2>&1 < /dev/null &
  disown
  echo started
"

echo "status: $STATUS"
echo "tail:   tail -f $STATUS"
