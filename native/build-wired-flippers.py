"""Build the experimental libpinmame from its branch and optionally deploy it with the wrapper."""

import argparse
import os
import platform
from pathlib import Path
import subprocess
import sys

BRANCH = "feat/wpc-wired-flippers"
ROOT = Path(__file__).resolve().parents[1]
HOSTS = {"win32": ("win", "win-x64", "Release/pinmame64.dll"),
         "linux": ("linux", "linux-x64", "libpinmame.so")}


def run(*args):
    subprocess.run(args, check=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo", default="https://github.com/vpinball/pinmame.git")
    parser.add_argument("--rid", help="Require the specified target when called by the player build")
    parser.add_argument("--expected-revision", default=os.environ.get("VPE_PINMAME_REVISION"),
                        help="Fail if the fetched branch tip differs from this full commit SHA")
    parser.add_argument("--deploy", action="store_true", help="Install into the Unity package (close Unity first)")
    args = parser.parse_args()
    if sys.platform not in HOSTS or platform.machine().lower() not in ("amd64", "x86_64"):
        parser.error("Build on 64-bit Windows or Linux")
    target, rid, library = HOSTS[sys.platform]
    if args.rid and args.rid != rid:
        parser.error(f"Build {args.rid} on the target platform. This host builds {rid}.")
    cache = ROOT / "native" / "obj" / "wired-flippers"
    run("git", "init", "--bare", cache / "repo.git")
    git = ["git", "-C", cache / "repo.git"]
    run(*git, "fetch", "--depth=1", args.repo, "refs/heads/" + BRANCH)
    revision = subprocess.check_output([*git, "rev-parse", "FETCH_HEAD"], text=True).strip()
    if args.expected_revision and revision != args.expected_revision.lower():
        parser.error(f"{BRANCH} points to {revision}, expected {args.expected_revision}")
    print(f"Building {BRANCH} at {revision}", flush=True)
    source = cache / revision / "src"
    build = cache / revision / rid
    source.mkdir(parents=True, exist_ok=True)
    run(*git, f"--work-tree={source}", "checkout", revision, "--", ".")
    (source / "CMakeLists.txt").write_bytes((source / "cmake/libpinmame/CMakeLists.txt").read_bytes())
    arch = ["-A", "x64"] if target == "win" else []
    run("cmake", "-S", source, "-B", build, *arch, f"-DPLATFORM={target}", "-DARCH=x64",
        "-DCMAKE_BUILD_TYPE=Release", "-DBUILD_STATIC=OFF")
    run("cmake", "--build", build, "--config", "Release", "--target", "pinmame_shared", "--parallel", "8")
    binary = (build / library).resolve(strict=True)
    print(binary, flush=True)
    if args.deploy:
        run("dotnet", "build", ROOT / "VisualPinball.Engine.PinMAME/VisualPinball.Engine.PinMAME.csproj",
            "-c", "Release", "-r", rid, f"-p:WiredFlippersLibrary={binary}")


if __name__ == "__main__":
    main()
