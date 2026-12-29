"""Start a code-only Unity port on Radical. All output goes under work/."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parent
WORK = ROOT / "work"
PACK = ROOT / "recovered"
ENGINE = Path(os.environ.get("RADICAL_ROOT") or ROOT.parent / "radical").resolve()
TOOLS = ENGINE / "tools"
# Windows uses the x64 dn2cpp package with Radical's build/radical.exe; Linux uses the native host and GameAssembly.so.
WINDOWS = os.name == "nt"
ARCH = "x64" if WINDOWS else "linux-x64"
PACKAGE = WORK / f"recovered-build/{ARCH}-dn2cpp"


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def new_pack(game, name, version, data=None):
    folders = [d for d in game.glob("*_Data") if d.is_dir() and (not data or d.name == data)]
    if len(folders) != 1:
        raise ValueError("Choose one Unity *_Data directory by name with --data")
    folder = folders[0]
    binary = game / "GameAssembly.dll"
    metadata = folder / "il2cpp_data/Metadata/global-metadata.dat"
    tools = {"cecil": "${MONO_CECIL}"}
    if binary.is_file() and metadata.is_file():
        identity = {"scripting": "il2cpp", "binary": binary.name,
                    "metadata": metadata.relative_to(game).as_posix(),
                    "builds": [{"name": version, "binary": digest(binary), "metadata": digest(metadata)}]}
        tools.update(rewind="${REWIND_EXE}", signatures="${REWIND_SIGNATURES}")
    else:
        managed = folder / "Managed"
        libraries = sorted(managed.glob("*.dll"))
        if not libraries or binary.exists() or metadata.exists():
            raise ValueError("Incomplete IL2CPP install or no managed DLLs")
        pins = {p.relative_to(game).as_posix(): digest(p) for p in libraries}
        identity = {"scripting": "mono", "managed_dir": managed.relative_to(game).as_posix(),
                    "builds": [{"name": version, "files": pins}]}
    return {"format": 1, "name": name, "game": identity, "toolchain": tools,
            "assemblies": [{"name": "Assembly-CSharp"}]}


def tool(script, *args):
    subprocess.run([sys.executable, "-I", TOOLS / script, *args], cwd=ROOT, check=True)


def initialize(args, game):
    doc = new_pack(game, args.name, args.version, args.data)
    if args.target == "vita":
        doc["vita"] = {"title_id": args.title_id, "title": args.name,
                       "data": f"ux0:radical-data/{args.title_id}/Data", "platform": "WindowsPlayer"}
    PACK.mkdir(exist_ok=True)
    text = json.dumps(doc, indent=2, ensure_ascii=False) + "\n"
    with tempfile.TemporaryDirectory(dir=WORK) as temp:
        candidate = Path(temp) / "game-pack.json"
        candidate.write_text(text, encoding="utf-8")
        tool("recovered/pack.py", candidate)
    with (PACK / "game-pack.json").open("x", encoding="utf-8", newline="\n") as out:
        out.write(text)
    print("Review the pins and assembly names in recovered/game-pack.json before committing.")


def audit(args, work=WORK, config="Release"):
    # PC packaging leaves the generated sources in the transpiler's output tree.
    cpp = work.resolve() / "recovered" / f"{ARCH}-{config.lower()}-dn2cpp" / "il2cpp/cpp"
    switches = []
    if args.two_d or args.physics3d is False:
        switches.append("--no-physics3d")
    if args.two_d or args.navmesh is False:
        switches.append("--no-navmesh")
    tool("audit_icalls.py", "--cpp-dir", cpp, *switches)


def run(game, frames, route):
    # Adapted from xob0t/superhot-radical port.py (MIT, copyright 2026 xob0t).
    if not 1 <= frames <= 2147483647:
        raise ValueError("--frames must be positive and fit a signed 32-bit integer")
    dn2cpp_command = runpy.run_path(str(TOOLS / "coverage/common.py")).get("dn2cpp_command")
    if dn2cpp_command is None:
        sys.exit(f"Update Radical at {ENGINE} for verified dn2cpp launches.")
    exe = ENGINE / ("build/radical.exe" if WINDOWS else "build-linux/radical")
    cmd = dn2cpp_command(exe, game, WORK, WORK / "typetrees", frames, pack=PACK, package=PACKAGE)
    forced = dict(RADICAL_WINDOW="hidden", RADICAL_AUDIO="null", RADICAL_FIXED_DT="1")
    if route:
        forced["RADICAL_INPUT_SCRIPT"] = str(route.resolve(strict=True))
    env = {k: v for k, v in os.environ.items() if k.upper() not in forced}
    env.update(forced)
    subprocess.run(cmd, cwd=WORK, env=env, check=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    init = commands.add_parser("init", help="create a pack from a clean local copy")
    init.add_argument("--name", required=True)
    init.add_argument("--version", required=True, help="build label")
    init.add_argument("--data", help="name of the Unity *_Data directory")
    init.add_argument("--target", choices=["vita"], help="also configure a target in the pack")
    init.add_argument("--title-id", help="unique Vita title ID, four capital letters and five digits")
    commands.add_parser("check", help="validate the pack without a game install")
    web = commands.add_parser("web", help="stage a browser site in a new work/ directory")
    web.add_argument("--base", type=Path, help="port-generated public browser base for direct Mono")
    web.add_argument("--out", type=Path, default=WORK / "web-site")
    build = commands.add_parser("build", help="build an offline Windows package and audit icalls")
    build.add_argument("--unity", required=True, nargs="+", help="Unity schema versions")
    scan = commands.add_parser("audit", help="repeat the audit on generated Windows x64 dn2cpp sources")
    scan.add_argument("--work", type=Path, default=WORK, help="pipeline work root (default: work/)")
    scan.add_argument("--config", choices=["Release", "Master"], default="Release")
    for command in (scan, build):
        command.add_argument("--physics3d", action=argparse.BooleanOptionalAction,
                             help="audit with RADICAL_PHYSICS3D (default: on)")
        command.add_argument("--navmesh", action=argparse.BooleanOptionalAction,
                             help="audit with RADICAL_NAVMESH (default: on)")
        command.add_argument("--2d", dest="two_d", action="store_true",
                             help="shorthand for --no-physics3d --no-navmesh")
    vita = commands.add_parser("vita", help="build the configured Vita package on the local-config host")
    launch = commands.add_parser("run", help="bounded, hidden and muted PC run")
    launch.add_argument("--frames", type=int, required=True)
    launch.add_argument("--route", type=Path)
    for command in (init, build, vita, launch):
        command.add_argument("--game", type=Path, default=os.environ.get("GAME_ROOT"))
    args = parser.parse_args()
    if args.command in ("build", "audit") and args.two_d and (args.physics3d or args.navmesh):
        parser.error("--2d conflicts with --physics3d and --navmesh")
    if not (TOOLS / "port_locate.py").is_file():
        parser.error("Set RADICAL_ROOT or check out Radical beside this port.")
    os.environ["RADICAL_ROOT"] = str(ENGINE)
    sys.path.insert(0, str(TOOLS))
    import port_locate
    api = {"pipeline": 4, "port_helpers": 1}
    if args.command == "run":
        api["run_harness"] = 3
    if args.command == "web":
        api["web_site"] = 1
    if args.command == "vita" or (args.command == "init" and args.target == "vita"):
        api["vita_target"] = 10
    port_locate.check_api(ENGINE, api, api)
    WORK.mkdir(exist_ok=True)
    if args.command == "check":
        return tool("recovered/pack.py", PACK)
    if args.command == "web":
        out = args.out.resolve()
        if not out.is_relative_to(WORK.resolve()):
            parser.error("--out must be inside work/")
        return tool("web-builder/stage_port.py", "--port", ROOT, "--out", out,
                    *(["--base", args.base.resolve()] if args.base else []))
    if args.command == "audit":
        return audit(args, args.work, args.config)
    if not args.game:
        parser.error("Set GAME_ROOT or pass --game")
    game = args.game.resolve(strict=True)
    if args.command == "init":
        if bool(args.target) != bool(args.title_id):
            parser.error("Use --target vita and --title-id together")
        return initialize(args, game)
    if args.command == "run":
        try:
            return run(game, args.frames, args.route)
        except ValueError as error:
            parser.error(str(error))
    stages = ["recover", "repair", "link", "il2cpp", "package"]
    if args.command == "vita":
        stages.append("vpk")
    else:
        tool("typetrees/gen_schema.py", *args.unity, "--out", WORK / "typetrees")
    tool("recovered/build.py", "--pack", PACK, "--work", WORK, "--backend", "dn2cpp",
         "--game", game, "--arch", "armv7" if args.command == "vita" else ARCH, *stages)
    if args.command == "build":
        audit(args)


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError) as error:
        sys.exit(str(error))
    except subprocess.CalledProcessError as error:
        sys.exit(error.returncode)
