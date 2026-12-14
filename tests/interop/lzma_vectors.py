"""LZMA / LZMA2 reference streams from liblzma (Python's lzma module) for BlueMail.Scanner's own decoder.

Writes tests/interop/out/lzma/<case>.lzma (raw stream) and <case>.bin (the original) plus cases.txt
("<case> <kind> <properties hex>" per line). Run in the tools container: python3 tests/interop/lzma_vectors.py
"""
import lzma
import os
import random

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "out", "lzma")
os.makedirs(OUT, exist_ok=True)
for f in os.listdir(OUT):
    os.remove(os.path.join(OUT, f))

rng = random.Random(20261214)
text = ("Hóa đơn tháng 12 - BlueMail kiểm tra LZMA. " * 200).encode("utf-8")
words = b" ".join(rng.choice([b"alpha", b"beta", b"gamma", b"delta", b"hop-dong", b"bao-gia", b"\x00\x01\x02"]) for _ in range(400000))
noise = bytes(rng.getrandbits(8) for _ in range(300000))
mixed = text + noise + words[:500000] + noise[:70000] + text

def lzma1(data, lc, lp, pb, dict_size=1 << 20, preset=6):
    f = [{"id": lzma.FILTER_LZMA1, "preset": preset, "dict_size": dict_size, "lc": lc, "lp": lp, "pb": pb}]
    props = bytes([(pb * 5 + lp) * 9 + lc]) + dict_size.to_bytes(4, "little")
    return lzma.compress(data, format=lzma.FORMAT_RAW, filters=f), props

def lzma2(data, preset=6):
    return lzma.compress(data, format=lzma.FORMAT_RAW, filters=[{"id": lzma.FILTER_LZMA2, "preset": preset}]), b""

cases = {
    "lzma1-text": ("lzma1",) + lzma1(text, 3, 0, 2),
    "lzma1-lc0-lp2-pb0": ("lzma1",) + lzma1(words[:200000], 0, 2, 0),
    "lzma1-lc4-pb4": ("lzma1",) + lzma1(words[:200000], 4, 0, 4),
    "lzma1-extreme-mixed": ("lzma1",) + lzma1(mixed, 3, 0, 2, 1 << 22, 9 | lzma.PRESET_EXTREME),
    "lzma1-empty": ("lzma1",) + lzma1(b"", 3, 0, 2),
    "lzma2-noise": ("lzma2",) + lzma2(noise),
    "lzma2-words-3mb": ("lzma2",) + lzma2(words + words[:1500000]),
    "lzma2-mixed": ("lzma2",) + lzma2(mixed, 9),
}
originals = {
    "lzma1-text": text, "lzma1-lc0-lp2-pb0": words[:200000], "lzma1-lc4-pb4": words[:200000], "lzma1-extreme-mixed": mixed,
    "lzma1-empty": b"", "lzma2-noise": noise, "lzma2-words-3mb": words + words[:1500000], "lzma2-mixed": mixed,
}
with open(os.path.join(OUT, "cases.txt"), "w") as index:
    for name, (kind, stream, props) in cases.items():
        with open(os.path.join(OUT, name + ".lzma"), "wb") as f:
            f.write(stream)
        with open(os.path.join(OUT, name + ".bin"), "wb") as f:
            f.write(originals[name])
        index.write(f"{name} {kind} {props.hex() or '-'}\n")
print(len(cases), "cases")
