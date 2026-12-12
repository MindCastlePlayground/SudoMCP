"""Generate the tray notification chimes using only the Python standard library."""

import math
import struct
import wave
from pathlib import Path


SAMPLE_RATE = 44_100
BITS = 16
ASSET_DIR = Path(__file__).resolve().parents[1] / "src" / "PwshMcp.Tray" / "Assets"


def smooth_envelope(position: float, duration: float, attack: float, release: float) -> float:
    """A raised-cosine attack and release, with a steady middle."""
    if position < 0 or position >= duration:
        return 0.0
    attack_gain = 1.0 if attack <= 0 else min(1.0, position / attack)
    release_gain = 1.0 if release <= 0 else min(1.0, (duration - position) / release)
    attack_gain = 0.5 - 0.5 * math.cos(math.pi * attack_gain)
    release_gain = 0.5 - 0.5 * math.cos(math.pi * release_gain)
    return attack_gain * release_gain


def synthesize(path: Path, duration: float, notes: list[tuple[float, float, float]], peak: float) -> None:
    """Write notes (start, duration, frequency) as a soft, mono PCM chime."""
    frame_count = round(duration * SAMPLE_RATE)
    samples = []
    for frame in range(frame_count):
        t = frame / SAMPLE_RATE
        value = 0.0
        for start, note_duration, frequency in notes:
            local_t = t - start
            if 0 <= local_t < note_duration:
                envelope = smooth_envelope(local_t, note_duration, 0.012, min(0.16, note_duration * 0.55))
                # A quiet octave partial gives the notes a warm bell-like edge.
                value += envelope * (
                    0.82 * math.sin(2 * math.pi * frequency * local_t)
                    + 0.18 * math.sin(2 * math.pi * frequency * 2 * local_t)
                )
        samples.append(value)

    peak_sample = max(abs(value) for value in samples) or 1.0
    scale = peak / peak_sample
    pcm = b"".join(struct.pack("<h", max(-32768, min(32767, round(value * scale * 32767)))) for value in samples)
    path.parent.mkdir(parents=True, exist_ok=True)
    with wave.open(str(path), "wb") as output:
        output.setnchannels(1)
        output.setsampwidth(BITS // 8)
        output.setframerate(SAMPLE_RATE)
        output.writeframes(pcm)


def main() -> None:
    # A two-step, gently rising call makes a pending request easy to recognize.
    synthesize(
        ASSET_DIR / "request.wav",
        0.75,
        [(0.015, 0.31, 659.25), (0.29, 0.42, 880.00)],
        peak=0.34,
    )
    # A compact two-note cadence marks a request that has passed.
    synthesize(
        ASSET_DIR / "pass.wav",
        0.40,
        [(0.012, 0.20, 783.99), (0.16, 0.22, 987.77)],
        peak=0.28,
    )


if __name__ == "__main__":
    main()
