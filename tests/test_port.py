"""Run with a sibling Radical checkout or set RADICAL_ROOT."""
import json
import os
from pathlib import Path
import runpy
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parents[1]
ENGINE = Path(os.environ.get("RADICAL_ROOT") or ROOT.parent / "radical").resolve()
WINDOWS = os.name == "nt"
ARCH = "x64" if WINDOWS else "linux-x64"
EXE = ENGINE / ("build/radical.exe" if WINDOWS else "build-linux/radical")
ASSEMBLY = "GameAssembly.dll" if WINDOWS else "GameAssembly.so"
sys.path.insert(0, str(ENGINE / "tools/recovered"))
import build


class TemplateTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.game = self.root / "install"
        self.port = self.root / "port"
        self.port.mkdir()
        shutil.copy2(ROOT / "port.py", self.port)
        shutil.copytree(ROOT / "web", self.port / "web")

    def cli(self, *args, ok=True):
        result = subprocess.run([sys.executable, "-I", "port.py", *args], cwd=self.port,
                                env=dict(os.environ, GAME_ROOT=str(self.game), RADICAL_ROOT=str(ENGINE)),
                                capture_output=True, text=True)
        self.assertEqual(result.returncode == 0, ok, result.stdout + result.stderr)
        return result

    def initialize(self, kind):
        init = ["init", "--name", "demo", "--version", "build 1"]
        self.cli(*init)
        self.cli(*init, ok=False)
        self.cli("check")
        pack = json.loads((self.port / "recovered/game-pack.json").read_text(encoding="utf-8"))
        self.assertNotIn("vita", pack)
        self.cli("web")
        site = self.port / "work/web-site/web"
        config = json.loads((site / "config.json").read_text(encoding="utf-8"))
        self.assertEqual(config["game"]["scripting"], kind)
        self.assertNotIn(str(self.game), json.dumps(config))
        self.assertNotIn("packageName", config)
        self.assertFalse(list(site.rglob("*.dll")))
        self.cli("web", "--out", "web", ok=False)
        invalid = self.cli("run", "--frames", "0", ok=False)
        self.assertEqual(invalid.returncode, 2)
        self.assertIn("--frames must be positive", invalid.stderr)
        return config["game"]

    def test_mono(self):
        dll = self.game / "Demo_Data/Managed/Assembly-CSharp.dll"
        dll.parent.mkdir(parents=True)
        dll.write_bytes(b"sample")
        game = self.initialize("mono")
        self.assertIn("Demo_Data/Managed/Assembly-CSharp.dll", game["builds"][0]["files"])

    def test_il2cpp(self):
        metadata = self.game / "Demo_Data/il2cpp_data/Metadata/global-metadata.dat"
        metadata.parent.mkdir(parents=True)
        metadata.write_bytes(b"metadata")
        (self.game / "GameAssembly.dll").write_bytes(b"binary")
        self.initialize("il2cpp")

    def test_run_uses_verified_offline_package_and_route(self):
        metadata = self.game / "Demo_Data/il2cpp_data/Metadata/global-metadata.dat"
        metadata.parent.mkdir(parents=True)
        metadata.write_bytes(b"metadata")
        (self.game / "GameAssembly.dll").write_bytes(b"shipped")
        self.cli("init", "--name", "demo", "--version", "v1")
        work = self.port / "work"
        package = work / f"recovered-build/{ARCH}-dn2cpp"
        package.mkdir(parents=True)
        dll = package / ASSEMBLY
        dll.write_bytes(b"offline")
        pack = build.packs.load(self.port / "recovered")
        (package / "build-info.json").write_text(json.dumps({
            "pack_digest": pack.digest, "game_build": "v1", "backend": "dn2cpp", "replaced": [],
            dll.name: build.sha256(dll),
        }))
        route = self.port / "input script.txt"
        route.touch()
        script = str(self.port / "port.py")
        argv = [script, "run", "--frames", "7", "--route", str(route)]
        env = dict(RADICAL_ROOT=str(ENGINE), GAME_ROOT=str(self.game), RADICAL_RENDER_SHOT="5")
        inherited = dict(env, Radical_Audio="device", radical_window="normal", RADICAL_AUDIO="device")
        with mock.patch.object(sys, "argv", argv), mock.patch.object(os, "environ", inherited), \
                mock.patch("subprocess.run") as run:
            runpy.run_path(script, run_name="__main__")
            run.assert_called_once_with(
                [EXE, "--game", self.game, "--game-assembly", dll,
                 "--work", work, "--schemas", work / "typetrees", "--frames", "7"],
                cwd=work, env=dict(env, RADICAL_WINDOW="hidden", RADICAL_AUDIO="null",
                                   RADICAL_FIXED_DT="1", RADICAL_INPUT_SCRIPT=str(route)), check=True)
            run.reset_mock()
            dll.write_bytes(b"changed")
            with self.assertRaisesRegex(SystemExit, "build again"):
                runpy.run_path(script, run_name="__main__")
            dll.unlink()
            with self.assertRaisesRegex(SystemExit, "build first"):
                runpy.run_path(script, run_name="__main__")
            run.assert_not_called()

    def test_optional_vita_target(self):
        dll = self.game / "Demo_Data/Managed/Assembly-CSharp.dll"
        dll.parent.mkdir(parents=True)
        dll.write_bytes(b"sample")
        init = ["init", "--name", "Demo", "--version", "1"]
        path = self.port / "recovered/game-pack.json"
        for args in (["--target", "vita"], ["--title-id", "DEMO00001"],
                     ["--target", "vita", "--title-id", "invalid"]):
            self.cli(*init, *args, ok=False)
            self.assertFalse(path.exists())
        self.cli(*init, "--target", "vita", "--title-id", "DEMO00001")
        self.cli("check")
        self.assertEqual(json.loads(path.read_text(encoding="utf-8"))["vita"], {
            "title_id": "DEMO00001", "title": "Demo", "platform": "WindowsPlayer",
            "data": "ux0:radical-data/DEMO00001/Data",
        })

    def test_incomplete(self):
        (self.game / "Demo_Data").mkdir(parents=True)
        self.cli("init", "--name", "demo", "--version", "1", ok=False)
        self.assertFalse((self.port / "recovered/game-pack.json").exists())

    def test_audit_generated_sources(self):
        for config, work, options, expected, status in [
            ("Release", "work", [], "physics3d=ON  navmesh=ON", 0),
            ("Master", "other work", ["--no-physics3d", "--navmesh"], "physics3d=OFF  navmesh=ON", 0),
            ("Release", "work", ["--physics3d", "--no-navmesh"], "physics3d=ON  navmesh=OFF", 1),
            ("Release", "work", ["--2d"], "physics3d=OFF  navmesh=OFF", 1),
        ]:
            with self.subTest(config=config, options=options):
                args = build.parser().parse_args(["--arch", ARCH, "--backend", "dn2cpp", "--config", config])
                with mock.patch.object(build, "WORK", self.port / work):
                    cpp = build.Paths(args).il2cpp_out / "cpp"
                cpp.mkdir(parents=True, exist_ok=True)
                (cpp / "generated.cpp").write_text(
                    'dn2cpp_radical_resolve_icall("UnityEngine.AI.NavMeshAgent::get_speed()");\n'
                    'dn2cpp_radical_resolve_icall("UnityEngine.Demo::Missing()");\n', encoding="utf-8")
                if config == "Master":
                    options += ["--work", work, "--config", config]
                result = self.cli("audit", *options, ok=status == 0)
                self.assertEqual(result.returncode, status)
                self.assertIn(str(cpp.resolve()), result.stdout)
                self.assertIn(expected, result.stdout)
                self.assertIn("[STUB] UnityEngine.Demo::Missing()", result.stdout)
                if status:
                    self.assertIn("[VITA-GAP] UnityEngine.AI.NavMeshAgent::get_speed()", result.stdout)

    def test_build_audits_pipeline_output(self):
        self.game.mkdir()
        script = self.port / "port.py"
        argv = [str(script), "build", "--game", str(self.game), "--unity", "2020.3.1f1", "--no-navmesh"]
        with mock.patch.object(sys, "argv", argv), mock.patch.dict(os.environ, RADICAL_ROOT=str(ENGINE)), \
                mock.patch("subprocess.run") as run:
            runpy.run_path(str(script), run_name="__main__")
        _, pipeline, audit = [call.args[0] for call in run.call_args_list]
        args = build.parser().parse_args(list(map(str, pipeline[3:])))
        with mock.patch.object(build, "WORK", Path(args.work)):
            cpp = build.Paths(args).il2cpp_out / "cpp"
        self.assertEqual(audit[2:], [ENGINE / "tools/audit_icalls.py", "--cpp-dir", cpp, "--no-navmesh"])

    def test_conflicting_audit_options(self):
        for feature in ("--physics3d", "--navmesh"):
            self.assertIn("--2d conflicts", self.cli("audit", "--2d", feature, ok=False).stderr)
