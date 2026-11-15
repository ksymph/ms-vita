#!/bin/bash
# Start a detached PSP2 build on the host and return immediately.
#
# Use this from the agent sandbox. `flatpak-spawn` children are reaped when the agent's shell
# exits, so a build must be detached with setsid to survive. Watch it with:
#
#   tail -f artifacts/unity-build-status.txt
#
# Usage:
#   tools/build-host.sh                    # Mono AOT (default), progress only
#   MS_SCRIPTING_BACKEND=IL2CPP tools/build-host.sh
#   MS_LOG_FILE=.../artifacts/unity-build.log tools/build-host.sh   # full editor log (GBs!)
set -eu

W=${MS_WORKSPACE:-/home/ksymph/Workspace/games/vita/monster_sanctuary}
STDOUT="$W/artifacts/unity-build-runner.stdout"

rm -f "$W/artifacts/unity-build-status.txt"

flatpak-spawn --host bash -lc "
  cd '$W'
  setsid nohup env \
    MS_SCRIPTING_BACKEND='${MS_SCRIPTING_BACKEND:-Mono2x}' \
    MS_DEV_BUILD='${MS_DEV_BUILD:-}' \
    MS_LOG_FILE='${MS_LOG_FILE:-}' \
    MS_BUILD_LOG_FILTER='${MS_BUILD_LOG_FILTER:-}' \
    MS_WORKSPACE='$W' \
    bash '$W/ms-vita/tools/run-build.sh' > '$STDOUT' 2>&1 < /dev/null &
  disown
  echo started
"

echo "status: $W/artifacts/unity-build-status.txt"
echo "tail:   tail -f $W/artifacts/unity-build-status.txt"
