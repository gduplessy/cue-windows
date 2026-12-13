"""Install the two optional Google model bundles. Called only by explicit setup."""
import hashlib
import os
from pathlib import Path
import sys
import tempfile
import urllib.request

MODELS = {
    "face": ("face_landmarker/face_landmarker", "64184e229b263107bc2b804c6625db1341ff2bb731874b0bcc2fe6544e0bc9ff"),
    "pose": ("pose_landmarker/pose_landmarker_lite", "59929e1d1ee95287735ddd833b19cf4ac46d29bc7afddbbf6753c459690d574a"),
}


def install(root):
    root.mkdir(parents=True, exist_ok=True)
    for name, (path, expected) in MODELS.items():
        target = root / (name + ".task")
        if target.exists() and hashlib.sha256(target.read_bytes()).hexdigest() == expected:
            continue
        url = f"https://storage.googleapis.com/mediapipe-models/{path}/float16/1/{name}_landmarker{'_lite' if name == 'pose' else ''}.task"
        with urllib.request.urlopen(url, timeout=60) as response:
            data = response.read(8 * 1024 * 1024)
        if hashlib.sha256(data).hexdigest() != expected:
            raise ValueError("Unexpected model checksum")
        with tempfile.NamedTemporaryFile(dir=root, delete=False) as temp:
            temp.write(data)
        os.replace(temp.name, target)


if __name__ == "__main__":
    install(Path(sys.argv[1]))
