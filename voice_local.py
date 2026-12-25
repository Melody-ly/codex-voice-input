"""Local Chinese/English dictation with two seconds of silence to finish.

The pipe accepts one of start, stop, cancel, quit per line. Only start opens
the microphone. The normal path holds only an input ring and ASR state in RAM.
--test-wav FILE (or - for stdin) uses the recognizer without opening a device.
"""

import ctypes as ct
import io
import json
import msvcrt
import os
from pathlib import Path
from queue import Empty
import sys
import time
import wave

sys.dont_write_bytecode = True
MODEL_ROOT = Path(__file__).resolve().parent / "models"
ASR_ID = "sherpa-onnx-x-asr-160ms-streaming-zipformer-transducer-zh-en-int8-2026-06-05"
RATE = 16_000
CHUNK_BYTES = 2 * (RATE * 80 // 1000)
VAD_FRAME = 512
WHDR_DONE = 1
WAVE_MAPPER = 0xFFFFFFFF
PAUSE_MS = 2000
NO_SPEECH_MS = 15000


class VoiceError(Exception):
    """A message safe to show in the launcher."""


def emit(kind, text="", reason=None):
    message = {"type": kind, "text": text}
    if reason is not None:
        message["reason"] = reason
    line = json.dumps(message, ensure_ascii=False)
    sys.stdout.buffer.write(line.encode("utf-8") + b"\n")
    sys.stdout.buffer.flush()


def load_model():
    """Find only local assets. No downloader or network fallback in the worker."""
    directory = Path(os.getenv("CODEX_DICTATION_ASR_DIR") or MODEL_ROOT / ASR_ID)
    detector = Path(os.getenv("CODEX_DICTATION_VAD_FILE") or MODEL_ROOT / "silero_vad.onnx")
    files = {
        "tokens": directory / "tokens.txt",
        "encoder": directory / "encoder.int8.onnx",
        "decoder": directory / "decoder.onnx",
        "joiner": directory / "joiner.int8.onnx",
    }
    if not all(path.is_file() for path in (*files.values(), detector)):
        raise VoiceError("本地语音模型不完整，请重新运行安装程序。")
    try:
        import numpy as np
        import sherpa_onnx as sherpa

        transducer = sherpa.OnlineRecognizer.from_transducer(
            **{name: str(path) for name, path in files.items()},
            sample_rate=RATE, num_threads=2, provider="cpu",
            decoding_method="greedy_search", enable_endpoint_detection=False,
        )
        config = sherpa.VadModelConfig()
        config.sample_rate = RATE
        config.num_threads = 1
        vad = config.silero_vad
        vad.model = str(detector)
        vad.window_size = VAD_FRAME
        vad.threshold = 0.45
        vad.min_speech_duration = 0.064
        vad.min_silence_duration = 0.064
        vad.max_speech_duration = 8.0
        detector = sherpa.VoiceActivityDetector(config, buffer_size_in_seconds=12)
        return Dictation(np, transducer, detector)
    except ImportError:
        raise VoiceError("缺少语音识别组件，请检查 Python 运行环境和依赖。") from None
    except Exception:
        raise VoiceError("加载语音模型失败，请检查模型文件和本地运行环境。") from None


def has_words(text):
    return any(char.isalnum() for char in text)


class Dictation:
    """Keep the two models warm while isolating each recording's stream.

    Both models see the same live audio. The ASR model also gets synthetic
    context for short utterances. Only real sample positions advance the
    endpoint clock, even when decoding falls behind or is faster than real time.
    """

    def __init__(self, np, transducer, detector):
        self.np = np
        self.asr = transducer
        self.vad = detector
        self.padding = np.zeros(RATE * 8 // 10, dtype=np.float32)
        self.discard()

    def discard(self):
        self.stream = None
        self.vad.reset()
        self.carry = self.padding[:0]
        self.processed = 0
        self.last_voice = None
        self.countdown = ""

    def begin(self):
        self.discard()
        self.stream = self.asr.create_stream()
        self.stream.accept_waveform(RATE, self.padding[:RATE // 2])

    def _detect(self, audio):
        """Map 80 ms waveIn deliveries to complete 32 ms Silero frames."""
        data = self.np.concatenate((self.carry, audio)) if self.carry.size else audio
        stop = data.size - data.size % VAD_FRAME
        for start in range(0, stop, VAD_FRAME):
            self.vad.accept_waveform(data[start:start + VAD_FRAME])
            self.processed += VAD_FRAME
            if self.vad.is_speech_detected():
                self.last_voice = self.processed
            # Only the activity flag is needed. Release completed speech clips.
            while not self.vad.empty():
                self.vad.pop()
        self.carry = data[stop:].copy()

    def _decode(self):
        while self.asr.is_ready(self.stream):
            self.asr.decode_stream(self.stream)
        return self.asr.get_result(self.stream).strip()

    def accept(self, pcm):
        audio = self.np.frombuffer(pcm, dtype="<i2").astype(self.np.float32)
        audio *= 1.0 / 32768
        self._detect(audio)
        self.stream.accept_waveform(RATE, audio)
        return self._decode()

    def finish(self):
        try:
            # Flush right context even if the user stopped on a final syllable.
            self.stream.accept_waveform(RATE, self.padding)
            self.stream.input_finished()
            return self._decode()
        finally:
            self.discard()

    def check(self, text):
        """Called when all completed microphone blocks have been processed."""
        countdown = ""
        if self.last_voice is None:
            if self.processed * 1000 >= NO_SPEECH_MS * RATE:
                return "timeout"
        else:
            left = PAUSE_MS - (self.processed - self.last_voice) * 1000 // RATE
            if left <= 0:
                return "silence"
            # Don't flash the number on every brief gap between syllables.
            if left <= PAUSE_MS - 240 and has_words(text):
                countdown = str((left + 999) // 1000)
        if countdown != self.countdown:
            self.countdown = countdown
            emit("countdown", countdown)
        return None


class WAVEFORMATEX(ct.Structure):
    _pack_ = 2
    _fields_ = [
        ("format", ct.c_ushort), ("channels", ct.c_ushort),
        ("rate", ct.c_uint32), ("bytes_per_sec", ct.c_uint32),
        ("block_align", ct.c_ushort), ("bits", ct.c_ushort), ("extra", ct.c_ushort),
    ]


class WAVEHDR(ct.Structure):
    _fields_ = [
        ("data", ct.c_void_p), ("length", ct.c_uint32), ("recorded", ct.c_uint32),
        ("user", ct.c_size_t), ("flags", ct.c_uint32), ("loops", ct.c_uint32),
        ("next_header", ct.c_void_p), ("reserved", ct.c_size_t),
    ]


def winmm():
    lib = ct.WinDLL("winmm.dll", winmode=0x800)  # LOAD_LIBRARY_SEARCH_SYSTEM32
    handle, uint, ptr = ct.c_void_p, ct.c_uint, ct.c_size_t
    lib.waveInOpen.argtypes = [ct.POINTER(handle), uint, ct.POINTER(WAVEFORMATEX), ptr, ptr, uint]
    for function in (lib.waveInPrepareHeader, lib.waveInAddBuffer, lib.waveInUnprepareHeader):
        function.argtypes = [handle, ct.POINTER(WAVEHDR), uint]
    for function in (lib.waveInStart, lib.waveInStop, lib.waveInReset, lib.waveInClose):
        function.argtypes = [handle]
    return lib


def check(code):
    if code:
        raise VoiceError({
            4: "麦克风被其他程序独占，请关闭占用麦克风的程序再试。",
            6: "未发现可用的录音设备，请检查麦克风。",
            32: "麦克风不支持所需的录音格式，请检查默认录音设备。",
        }.get(code, "无法使用麦克风，请检查默认输入设备和 Windows 桌面应用麦克风权限。"))


class Microphone:
    """Poll WHDR_DONE in FIFO order so no native callback runs Python."""

    def __init__(self):
        self.api = winmm()
        self.handle = ct.c_void_p()
        self.buffers = []
        self.index = 0
        self.last_data = 0.0

    def start(self):
        fmt = WAVEFORMATEX(1, 1, RATE, RATE * 2, 2, 16, 0)
        handle = ct.c_void_p()
        check(self.api.waveInOpen(ct.byref(handle), WAVE_MAPPER, ct.byref(fmt), 0, 0, 0))
        self.handle = handle
        try:
            for _ in range(20):
                block = ct.create_string_buffer(CHUNK_BYTES)
                hdr = WAVEHDR(ct.addressof(block), CHUNK_BYTES)
                check(self.api.waveInPrepareHeader(self.handle, ct.byref(hdr), ct.sizeof(hdr)))
                self.buffers.append((hdr, block))  # keep both alive until unprepared
                check(self.api.waveInAddBuffer(self.handle, ct.byref(hdr), ct.sizeof(hdr)))
            check(self.api.waveInStart(self.handle))
            self.last_data = time.monotonic()
        except Exception:
            self.close()
            raise

    def read(self):
        hdr, block = self.buffers[self.index]
        if not hdr.flags & WHDR_DONE:
            if time.monotonic() - self.last_data > 6:
                raise VoiceError("麦克风没有返回音频，请检查输入设备后重试。")
            return None
        pcm = block[:hdr.recorded & ~1]
        hdr.recorded = 0
        check(self.api.waveInAddBuffer(self.handle, ct.byref(hdr), ct.sizeof(hdr)))
        self.index = (self.index + 1) % len(self.buffers)
        self.last_data = time.monotonic()
        return pcm

    def close(self, keep=False):
        if not self.handle.value:
            return b""
        # Stop returns the partially recorded buffer. Reset returns all remaining
        # queued buffers, including empty ones. Close before decoding the tail.
        stopped = self.api.waveInStop(self.handle)
        reset = self.api.waveInReset(self.handle)
        tail = []
        for hdr, block in self.buffers[self.index:] + self.buffers[:self.index]:
            if keep and hdr.flags & WHDR_DONE and hdr.recorded:
                tail.append(block[:hdr.recorded & ~1])
            self.api.waveInUnprepareHeader(self.handle, ct.byref(hdr), ct.sizeof(hdr))
        if self.api.waveInClose(self.handle):
            # The driver might still own a buffer. Keep the objects alive and
            # let process teardown release its device instead of reusing it.
            emit("error", "录音设备关闭失败，请重新打开语音输入。")
            raise SystemExit(1)
        self.handle.value = None
        self.buffers.clear()
        if keep:
            check(stopped or reset)
        return b"".join(tail)


class PipeCommands:
    """Do not block the Windows CRT during model startup."""
    def __init__(self):
        self.handle = ct.c_void_p(msvcrt.get_osfhandle(0))
        self.peek = ct.WinDLL("kernel32.dll", winmode=0x800).PeekNamedPipe
        self.peek.argtypes = [ct.c_void_p, ct.c_void_p, ct.c_uint32, ct.c_void_p,
                              ct.POINTER(ct.c_uint32), ct.c_void_p]
        self.pending = b""

    def get(self, timeout=None):
        while True:
            if b"\n" in self.pending:
                item, self.pending = self.pending.split(b"\n", 1)
                command = item.removeprefix(b"\xef\xbb\xbf").strip()
                if command in (b"start", b"stop", b"cancel", b"quit"):
                    return command
                continue
            n = ct.c_uint32()
            if not self.peek(self.handle, None, 0, None, ct.byref(n), None):
                return b"quit"
            if n.value:
                try:
                    data = os.read(0, min(n.value, 1024))
                except OSError:
                    return b"quit"
                if not data:
                    return b"quit"
                self.pending += data
                if len(self.pending) > 4096:
                    return b"quit"
                continue
            if timeout is not None:
                if timeout:
                    time.sleep(timeout)
                raise Empty
            time.sleep(0.045)


def run(commands):
    recognizer = mic = None
    last = ""
    pending = None
    try:
        recognizer = load_model()
        emit("ready")
    except VoiceError as exc:
        emit("error", str(exc))
    try:
        while True:
            try:
                reason = None
                try:
                    if pending is not None:
                        command, pending = pending, None
                    else:
                        command = commands.get(timeout=None if mic is None else 0)
                except Empty:
                    pcm = mic.read()
                    if pcm:
                        text = recognizer.accept(pcm)
                        if text != last:
                            last = text
                            emit("partial", text)
                        # Drain all pending audio before deciding on the endpoint.
                        # A new word may already be in the next queued buffer.
                        continue
                    reason = recognizer.check(last)
                    if reason is None:
                        time.sleep(0.010)
                        continue
                    command = b"stop"
                if command == b"quit":
                    break
                if command == b"start" and mic is None:
                    if recognizer is None:
                        recognizer = load_model()
                        emit("ready")
                    recognizer.begin()
                    last = ""
                    mic = Microphone()
                    mic.start()
                    emit("listening")
                elif command in (b"stop", b"cancel") and mic is not None:
                    tail = mic.close(keep=command == b"stop")
                    mic = None
                    if command == b"cancel":
                        # Drop the previous stream without decoding or submitting it.
                        recognizer.discard()
                        emit("cancelled")
                    else:
                        if tail:
                            recognizer.accept(tail)
                        final = recognizer.finish().strip()
                        if reason == "timeout" or not has_words(final):
                            final = ""
                        # Check once more after decoding the tail: the client
                        # may have lost focus or closed while ASR was busy.
                        try:
                            pending = commands.get(timeout=0)
                        except Empty:
                            pending = None
                        if pending == b"quit":
                            break
                        if pending == b"cancel":
                            pending = None
                            emit("cancelled")
                        else:
                            emit("final", final, reason=reason or "manual")
                    last = ""
            except BrokenPipeError:
                break
            except Exception as exc:
                if mic is not None:
                    mic.close()
                    mic = None
                last = ""
                if not isinstance(exc, VoiceError):
                    recognizer = None
                elif recognizer is not None:
                    recognizer.discard()
                emit("error", str(exc) if isinstance(exc, VoiceError) else "本地语音识别失败，请重新开始。")
    finally:
        if mic is not None:
            mic.close()


def test_wav(path):
    recognizer = load_model()
    emit("ready")
    # wave's chunk parser can seek even in a PCM header on Python 3.12.
    with wave.open(io.BytesIO(sys.stdin.buffer.read()) if path == "-" else path, "rb") as source:
        if source.getparams()[:3] != (1, 2, RATE) or source.getcomptype() != "NONE":
            raise VoiceError("请使用 16 kHz、16 位、单声道 PCM WAV 文件。")
        recognizer.begin()
        while pcm := source.readframes(CHUNK_BYTES // 2):
            recognizer.accept(pcm)
        emit("final", recognizer.finish())


def main():
    if len(sys.argv) == 3 and sys.argv[1] == "--test-wav":
        test_wav(sys.argv[2])
    elif len(sys.argv) == 1:
        run(PipeCommands())
    else:
        raise VoiceError("无法识别启动参数。")


if __name__ == "__main__":
    try:
        main()
    except BrokenPipeError:
        pass
    except Exception as exc:
        emit("error", str(exc) if isinstance(exc, VoiceError) else "无法启动本地语音服务或读取测试音频。")
        sys.exit(1)
