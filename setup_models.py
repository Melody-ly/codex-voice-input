"""Download only the model weights used by voice_local.py. Run at install time."""
import argparse
import hashlib
import os
import shutil
import tarfile
import tempfile
import time
from pathlib import Path
from urllib.request import urlopen


ASR = "sherpa-onnx-x-asr-160ms-streaming-zipformer-transducer-zh-en-int8-2026-06-05"
VAD = "silero_vad.onnx"
BASE = "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/"
ARCHIVE_HASH = "bdf2c0f2474d34bf479871b0f298c74a6f6bf15f24a492dc5401aa3041811915"
HASHES = {
    VAD: "9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6",
    ASR + "/encoder.int8.onnx": "aad87c04ae3a6332f14560f602b830bafa669e6d8f0db9879debc7c5071765c8",
    ASR + "/decoder.onnx": "fd2ac10c5936a1411f7a68e669e8cfec882b17791dd2ca44ab9baf69bb8ab855",
    ASR + "/joiner.int8.onnx": "82e88dad29301e29144565cd3b7347fa163f07ddb30ea60346b7c4c536adf4ba",
    ASR + "/tokens.txt": "ad0df596d9cc60c90795409549ccf7d1c4f901bdc060dd6b2b067d9ef2fddfaf",
}
ROOT = Path(__file__).resolve().parent / "models"


def matches(path, digest):
    if not path.is_file():
        return False
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest() == digest


def fetch(name, path, size, digest):
    for attempt in range(3):
        print(f"Downloading {name} ({size / 1e6:.1f} MB)", flush=True)
        try:
            with urlopen(BASE + name, timeout=60) as source, path.open("wb") as output:
                if not source.url.startswith("https://"):
                    raise ValueError("Expected HTTPS")
                while block := source.read(1024 * 512):
                    if output.tell() + len(block) > size:
                        raise ValueError("Unexpected model size")
                    output.write(block)
            if path.stat().st_size != size:
                raise OSError("Incomplete model download")
            if not matches(path, digest):
                raise ValueError(f"SHA-256 mismatch: {name}")
            return
        except OSError:
            if attempt == 2:
                raise
            time.sleep(2 ** attempt)


def install(cache=None):
    missing = [key for key, digest in HASHES.items() if not matches(ROOT / key, digest)]
    if not missing:
        print("All five speech model files verified.")
        return
    ROOT.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT) as scratch:
        tmp = Path(scratch)
        (tmp / ASR).mkdir()
        if cache is not None:
            for key in missing:
                if not matches(cache / key, HASHES[key]):
                    raise ValueError(f"Missing or invalid cached file: {key}")
                shutil.copyfile(cache / key, tmp / key)
        else:
            if VAD in missing:
                fetch(VAD, tmp / VAD, 643854, HASHES[VAD])
            if any(key != VAD for key in missing):
                archive = tmp / "asr.tar.bz2"
                fetch(ASR + ".tar.bz2", archive, 134370008, ARCHIVE_HASH)
                # Never unpack arbitrary paths, links, scripts or bundled test audio.
                with tarfile.open(archive, "r|bz2") as tar:
                    for member in tar:
                        if member.name not in missing or not member.name.startswith(ASR + "/"):
                            continue
                        if not member.isfile():
                            raise ValueError("Invalid archive member")
                        with tar.extractfile(member) as src, (tmp / member.name).open("xb") as dst:
                            shutil.copyfileobj(src, dst)
        for key in missing:
            if not matches(tmp / key, HASHES[key]):
                raise ValueError(f"SHA-256 mismatch: {key}")
        (ROOT / ASR).mkdir(exist_ok=True)
        for key in missing:
            os.replace(tmp / key, ROOT / key)
    print("All five speech model files verified.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--cache", type=Path, help="Read extracted models from an existing local directory")
    install(parser.parse_args().cache)
