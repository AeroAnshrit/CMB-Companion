import argparse
import json
from pathlib import Path
import shutil
import subprocess


parser = argparse.ArgumentParser(description="Install the CMB avatar controls into Mate Engine X3.3.")
parser.add_argument("game", type=Path, help="The folder containing MateEngineX.exe")
parser.add_argument("compiler", type=Path, help="Path to Roslyn's csc.dll from Microsoft.Net.Compilers.Toolset")
args = parser.parse_args()
game = args.game.resolve(strict=True)
managed = game / "MateEngineX_Data" / "Managed"
if not (game / "MateEngineX.exe").is_file() or not managed.is_dir():
    parser.error("Choose the folder containing MateEngineX.exe and MateEngineX_Data")
if "MateEngineX.exe" in subprocess.check_output(["tasklist.exe", "/FI", "IMAGENAME eq MateEngineX.exe"], text=True):
    parser.error("Exit Mate Engine before installing the avatar controls")

manifest = managed.parent / "ScriptingAssemblies.json"
startup = managed.parent / "RuntimeInitializeOnLoads.json"
assemblies = json.loads(manifest.read_text(encoding="utf-8-sig"))
initializers = json.loads(startup.read_text(encoding="utf-8-sig"))
if len(assemblies["names"]) != len(assemblies["types"]):
    raise RuntimeError("Mate Engine's assembly manifest arrays do not match")

backup = game / "CMBCompanionBackups"
backup.mkdir(exist_ok=True)
for file in (manifest, startup):
    original = backup / file.name
    if not original.exists():
        shutil.copyfile(file, original)

assembly_name = "CMBCompanionAvatar"
plugin = managed / f"{assembly_name}.dll"
references = ["mscorlib", "System", "System.Core", "Assembly-CSharp", "UnityEngine.CoreModule",
              "UnityEngine.AnimationModule", "UnityEngine.AudioModule", "UnityEngine.JSONSerializeModule"]
staged = backup / plugin.name
subprocess.run(["dotnet", str(args.compiler.resolve(strict=True)), "-nologo", "-nostdlib", "-target:library",
                f"-out:{staged}", *(f"-r:{managed / (name + '.dll')}" for name in references),
                str(Path(__file__).with_name("AvatarBridge.cs").resolve())], check=True)
temporary_plugin = plugin.with_suffix(".dll.tmp")
shutil.copyfile(staged, temporary_plugin)
temporary_plugin.replace(plugin)

if plugin.name not in assemblies["names"]:
    assemblies["names"].append(plugin.name)
    assemblies["types"].append(16)
if not any(entry["assemblyName"] == assembly_name for entry in initializers["root"]):
    initializers["root"].append({"assemblyName": assembly_name, "nameSpace": "CMBCompanion", "className": "AvatarBridge",
                                 "methodName": "Initialize", "loadTypes": 0, "isUnityClass": False})
for file, data in ((manifest, assemblies), (startup, initializers)):
    temporary = file.with_suffix(".json.tmp")
    temporary.write_text(json.dumps(data, separators=(",", ":")), encoding="utf-8")
    temporary.replace(file)
print("Installed native CMB avatar controls.")
