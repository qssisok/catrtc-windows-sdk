"""Restore the reviewed CatRTC native pair from workflow artifacts or its published nupkg."""
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import zipfile

HERE = Path(__file__).resolve().parent
LOCK = json.loads((HERE / "native-lock.json").read_text(encoding="utf-8"))
REPO = "qssisok/catrtc-windows-sdk"


def verify(path, expected):
    if hashlib.sha256(path.read_bytes()).hexdigest() != expected:
        raise ValueError(f"Native audio digest mismatch for {path.name}")


def from_package(package, root):
    with zipfile.ZipFile(package) as archive:
        for key in LOCK["sha256"]:
            platform, name = key.split("/")
            rid = "osx-arm64" if platform == "mac-arm64" else platform
            prefix = f"runtimes/{rid}/native" if name.endswith((".dll", ".dylib")) else f"licenses/{rid}"
            target = root / key
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(archive.read(f"{prefix}/{name}"))


def main(root, package=None):
    if package:
        from_package(package, root)
    elif not all((root / key).is_file() for key in LOCK["sha256"]):
        try:
            for platform in ("win-x64", "mac-arm64"):
                subprocess.run(["gh", "run", "download", str(LOCK["run"]), "--repo", REPO,
                                "--name", "native-" + platform, "--dir", str(root / platform)], check=True)
        except subprocess.CalledProcessError:
            # GitHub expires workflow artifacts. The immutable NuGet also contains all native assets.
            with tempfile.TemporaryDirectory() as tmp:
                name = "Keke.CatRTC.Net.1.4.0.nupkg"
                subprocess.run(["gh", "release", "download", "v1.4.0", "--repo", REPO,
                                "--pattern", name, "--dir", tmp], check=True)
                from_package(Path(tmp) / name, root)
    for key, expected in LOCK["sha256"].items():
        verify(root / key, expected)
        if key.endswith("build.json"):
            metadata = json.loads((root / key).read_text(encoding="utf-8"))
            for name, digest in metadata["source"].items():
                verify(HERE / name, digest)
    print("Verified Windows x64 and macOS arm64 native payloads and sources")


if __name__ == "__main__":
    main(Path(sys.argv[1]), *sys.argv[2:])
