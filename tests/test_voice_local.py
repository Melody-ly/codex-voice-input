"""Offline tests using Windows speech synthesis and a virtual input device.

Use the same Python environment as the worker. The full suite uses the
Simplified Chinese and US English Windows desktop synthesis voices.
"""

import base64
import importlib
import os
from pathlib import Path
from queue import Empty
import subprocess
import sys
from unittest.mock import patch

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
v = importlib.import_module(Path(__file__).stem.removeprefix("test_"))


def synthesize(english=False):
    command = r"""
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
Add-Type -AssemblyName System.Speech
$voice = New-Object System.Speech.Synthesis.SpeechSynthesizer
$wave = [IO.MemoryStream]::new()
try {
    $locale = 'zh-CN'
    $message = "请打开计算器"
    $available = $voice.GetInstalledVoices([cultureinfo]$locale) | Where-Object Enabled
    if (-not $available) { exit 20 }
    $voice.SelectVoice(($available | Select-Object -First 1).VoiceInfo.Name)
    $format = [System.Speech.AudioFormat.SpeechAudioFormatInfo]::new(16000,[System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen,[System.Speech.AudioFormat.AudioChannel]::Mono)
    $voice.SetOutputToAudioStream($wave,$format)
    $voice.Speak($message)
    $voice.SetOutputToNull()
    [Convert]::ToBase64String($wave.ToArray())
} finally { $wave.Dispose(); $voice.Dispose() }
"""
    if english:
        command = command.replace("zh-CN", "en-US").replace("请打开计算器", "Please open the calculator")
    powershell = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
    result = subprocess.run(
        [str(powershell), "-NoProfile", "-NonInteractive",
         "-EncodedCommand", base64.b64encode(command.encode("utf-16-le")).decode()],
        stdout=subprocess.PIPE, creationflags=subprocess.CREATE_NO_WINDOW, timeout=25,
    )
    if result.returncode == 20:
        print("Skipped missing Windows voice:", "en-US" if english else "zh-CN")
        return None
    result.check_returncode()
    pcm = base64.b64decode(result.stdout)
    samples = memoryview(pcm).cast("h")
    end = max(i for i, value in enumerate(samples) if abs(value) >= 260)
    return pcm[:2 * (end + 1)]


def quiet(ms):
    return bytes(ms * 2 * v.RATE // 1000)


class TestMic:
    """Intermittent audio callbacks with an optional simulated decoder backlog."""

    def __init__(self, pcm, backlog=0):
        self.pcm = pcm
        self.backlog = backlog
        self.delivered = 0
        self.live = False
        self.waiting = False
        self.stops = 0

    @property
    def ms(self):
        return self.delivered * 500 // v.RATE

    def start(self):
        assert not self.live
        self.live = True

    def close(self, keep=False):
        assert self.live
        self.live = False
        self.stops += 1
        return b""

    def read(self):
        assert self.live
        if self.waiting and (not self.backlog or not self.backlog[0] <= self.ms < self.backlog[1]):
            self.waiting = False
            return None
        self.waiting = True
        part = self.pcm[self.delivered:self.delivered + v.CHUNK_BYTES]
        self.delivered += len(part)
        return part


class Commands:
    def __init__(self, mic, command, late_cancel):
        self.mic = mic
        self.started = False
        self.command = command
        self.late_cancel = late_cancel
        self.poll_count = 0

    def get(self, timeout=None):
        self.poll_count += 1
        assert self.poll_count < 3000, "Test microphone ran out of input"
        if not self.started:
            self.started = True
            return b"start"
        if timeout is None:
            return b"quit"
        if not self.mic.live and self.late_cancel:
            return b"cancel"
        if self.mic.delivered >= len(self.mic.pcm) and self.command is not None:
            call, self.command = self.command, None
            return call
        raise Empty


def scenario(name, recognizer, pcm, command=None, backlog=0, late_cancel=False):
    events = []
    mic = TestMic(pcm, backlog)

    def report(kind, text="", reason=None):
        if kind == "final":
            assert not mic.live, "Microphone must close before returning final"
        events.append((kind, text, reason))

    with (patch.object(v, "emit", report), patch.object(v, "load_model", lambda: recognizer),
          patch.object(v, "Microphone", lambda: mic), patch.object(v.time, "sleep", lambda duration: None)):
        v.run(Commands(mic, command, late_cancel))
    assert not mic.live and mic.stops == 1
    assert [k for k, _, _ in events][:2] == ["ready", "listening"]
    assert not any(k == "error" for k, _, _ in events), events
    countdown = [t for k, t, _ in events if k == "countdown"]
    assert all(x != y for x, y in zip(countdown, countdown[1:]))
    results = [(t, r) for k, t, r in events if k == "final"]
    print(name, mic.ms, "ms, countdown", countdown, "final", results, flush=True)
    if command == b"cancel" or late_cancel:
        assert not results and events[-1][0] == "cancelled"
    elif command == b"quit":
        assert not results
    else:
        assert len(results) == 1, events
        return mic.ms, countdown, *results[0]


def main():
    if not __debug__:
        raise RuntimeError("Run the tests without Python's -O flag.")
    cn = synthesize()
    en = synthesize(english=True)
    if not cn and not en:
        raise RuntimeError("Install a zh-CN or en-US Windows desktop speech synthesis voice.")
    word = "计算器" if cn else "calculator"
    utterance = quiet(400) + (cn or en)
    length = len(utterance) * 500 // v.RATE
    print("Synthetic speech ends at", length, "ms", flush=True)
    recognizer = v.load_model()
    ms, count, text, why = scenario("single", recognizer, utterance + quiet(4200))
    assert 2000 <= ms - length <= 2420 and why == "silence" and word in text.casefold()
    assert count[-2:] == ["2", "1"]
    both = utterance + quiet(1100) + utterance
    ms, count, text, why = scenario("resumed", recognizer, both + quiet(4200))
    assert 2000 <= ms - (2 * length + 1100) <= 2420
    assert "" in count and why == "silence" and text.casefold().count(word) == 2
    busy = utterance + quiet(1470) + utterance
    ms, count, text, why = scenario("backlog", recognizer, busy + quiet(4200),
                                    backlog=(length + 1480, length + 3110))
    assert 2000 <= ms - (2 * length + 1470) <= 2420
    assert why == "silence" and text.casefold().count(word) == 2
    ms, count, text, why = scenario("no voice", recognizer, quiet(16000))
    assert 15000 <= ms <= 15100 and not text and not count and why == "timeout"
    ms, count, text, why = scenario("manual", recognizer, utterance, b"stop")
    assert why == "manual" and word in text.casefold()
    ms, count, text, why = scenario("manual silent", recognizer, quiet(640), b"stop")
    assert why == "manual" and not text
    scenario("cancel", recognizer, utterance + quiet(1550), b"cancel")
    scenario("late cancel", recognizer, utterance + quiet(4200), late_cancel=True)
    scenario("client exit", recognizer, utterance, b"quit")
    if cn and en:
        _, _, text, why = scenario("English", recognizer, quiet(400) + en + quiet(4200))
        assert why == "silence" and "calculator" in text.casefold()
    print("Synthetic tests passed. No microphone or network used.")


if __name__ == "__main__":
    main()
