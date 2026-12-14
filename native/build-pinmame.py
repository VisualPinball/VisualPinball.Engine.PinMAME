"""Build the desktop libpinmame shared library used by the Unity wrapper."""

from pathlib import Path
import platform
import shutil
import subprocess
import sys

BRANCH = "feat/wpc-wired-flippers"
REPO = "https://github.com/vpinball/pinmame.git"


def run(*args):
    subprocess.run(args, check=True)


def build(source, target, arch, library):
    output = source.parent / arch
    generator = ["-A", "Win32" if arch == "x86" else "x64"] if target == "win" else []
    run("cmake", "-S", source, "-B", output, *generator, f"-DPLATFORM={target}", f"-DARCH={arch}",
        "-DCMAKE_BUILD_TYPE=Release", "-DBUILD_STATIC=OFF")
    run("cmake", "--build", output, "--config", "Release", "--target", "pinmame_shared", "--parallel", "8")
    return (output / library).resolve(strict=True)


def main(rid):
    if rid not in ("win-x64", "win-x86", "linux-x64", "osx"):
        raise SystemExit(f"Unsupported desktop target: {rid}")
    if rid == "linux-x64" and (sys.platform != "linux" or platform.machine() != "x86_64"):
        raise SystemExit("Build linux-x64 on x86_64 Linux or in WSL")
    out = Path(__file__).resolve().parent / "obj" / rid
    out.mkdir(parents=True, exist_ok=True)
    source = out / "source"
    run("git", "init", "-q", source)
    git = ["git", "-C", source]
    run(*git, "fetch", "--depth=1", REPO, "refs/heads/" + BRANCH)
    run(*git, "checkout", "--quiet", "--detach", "FETCH_HEAD")
    revision = subprocess.check_output([*git, "rev-parse", "HEAD"], text=True).strip()
    print(f"Building libpinmame {BRANCH} at {revision} for {rid}", flush=True)
    project = source / "CMakeLists.txt"
    contents = (source / "cmake/libpinmame/CMakeLists.txt").read_bytes()
    if not project.exists() or project.read_bytes() != contents:
        project.write_bytes(contents)

    if rid == "osx":
        libraries = [build(source, "macos", arch, "libpinmame.dylib") for arch in ("arm64", "x64")]
        run("lipo", "-create", *libraries, "-output", out / "libpinmame.dylib")
    elif rid == "linux-x64":
        shutil.copy2(build(source, "linux", "x64", "libpinmame.so"), out / "libpinmame.so")
    else:
        name = "pinmame64.dll" if rid == "win-x64" else "pinmame.dll"
        shutil.copy2(build(source, "win", rid[4:], "Release/" + name), out / "pinmame.dll")


if __name__ == "__main__":
    main(sys.argv[1])
