#!/bin/bash
# Host-side PSP2 build runner. Kept on the host (not in the sandbox) so it survives the
# agent shell: the sandbox reaps its children, the host does not.
set -u
export WINEPREFIX="$HOME/.wine-unity2018"
export WINEDLLOVERRIDES="wldap32=n"
export SCE_PSP2_SDK_DIR='C:\vitasdk\PSVITA\sdk'
export SCE_ROOT_DIR='C:\Program Files (x86)\SCE'
export WINEDEBUG=-all

W=/home/ksymph/Workspace/games/vita/monster_sanctuary
PROJECT="Z:\\home\\ksymph\\Workspace\\games\\vita\\monster_sanctuary\\work\\ms-2018.2.19f1-vita"
OUT="Z:\\home\\ksymph\\Workspace\\games\\vita\\monster_sanctuary\\builds\\ms-2018.2.19f1-vita\\TempBuild"
STATUS="Z:\\home\\ksymph\\Workspace\\games\\vita\\monster_sanctuary\\artifacts\\unity-build-status.txt"

# Unity 2018.2 asserts and cancels the build if the previous build's staging folder is
# still present ("!IsDirectoryCreated(kManagedDllsFolder)"). Always start clean.
rm -rf "$W/work/ms-2018.2.19f1-vita/Temp/StagingArea" "$W/builds/ms-2018.2.19f1-vita"
rm -f "$W/work/ms-2018.2.19f1-vita/Temp/UnityLockfile"

export MS_BUILD_OUTPUT="$OUT"
export MS_BUILD_STATUS="$STATUS"
export MS_SCRIPTING_BACKEND="${MS_SCRIPTING_BACKEND:-IL2CPP}"

cd "$WINEPREFIX/drive_c" || exit 1
echo "$(date +%H:%M:%S) runner-start" >> "$W/artifacts/unity-build-runner.txt"
wine "C:\\Unity\\2018.2.19f1\\Editor\\Unity.exe" \
  -batchmode -nographics -quit \
  -accept-apiupdate \
  -buildTarget PSP2 \
  -projectPath "$PROJECT" \
  -executeMethod MSBuild.Build \
  -logFile "Z:\\home\\ksymph\\Workspace\\games\\vita\\monster_sanctuary\\artifacts\\unity-build.log"
rc=$?
echo "UNITY_RC=$rc" >> "$W/artifacts/unity-build-runner.txt"
exit $rc
