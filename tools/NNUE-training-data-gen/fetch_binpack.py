"""
Downloads the first part of Stockfish's nodes5000pv2_UHO.binpack (40 GB in full).

The binpack format is a sequence of independent chunks of about 1 MiB:
    "BINP" | chunk size (uint32, little-endian, header not included) | chunk data
Games never cross a chunk boundary, so stopping after any whole chunk leaves a valid,
smaller binpack that bullet's SfBinpackLoader can read.

Usage:
    python fetch_binpack.py            download the first 1024 MB
    python fetch_binpack.py 512        download the first 512 MB

Writes ./data/nodes5000pv2_UHO_<MB>MB.binpack
"""

import sys
import time
import urllib.request
from pathlib import Path

URL = ("https://huggingface.co/datasets/official-stockfish/master-binpacks/"
       "resolve/main/nodes5000pv2_UHO.binpack")
OUT_DIR = Path(__file__).resolve().parent / "data"

DEFAULT_MB = 1024
MAX_CHUNK_SIZE = 100 * 1024 * 1024  # Stockfish's own sanity limit
PROGRESS_EVERY = 64 * 1024 * 1024


def read_exact(stream, n: int) -> bytes:
    buf = bytearray()
    while len(buf) < n:
        part = stream.read(n - len(buf))
        if not part:
            break
        buf += part
    return bytes(buf)


def main():
    target_mb = int(sys.argv[1]) if len(sys.argv) > 1 else DEFAULT_MB
    target = target_mb * 1024 * 1024

    OUT_DIR.mkdir(parents=True, exist_ok=True)
    out_path = OUT_DIR / f"nodes5000pv2_UHO_{target_mb}MB.binpack"
    part_path = out_path.with_name(out_path.name + ".part")

    print(f"Downloading the first {target_mb:,} MB of {URL}")
    total = 0
    chunks = 0
    next_report = PROGRESS_EVERY
    start = time.time()

    # Stream the file chunk by chunk and close the connection once we have enough
    with urllib.request.urlopen(URL) as resp, open(part_path, "wb") as f:
        while total < target:
            header = read_exact(resp, 8)
            if len(header) < 8:
                break  # end of file
            if header[:4] != b"BINP":
                sys.exit(f"Bad chunk header at byte {total}: {header!r}")
            size = int.from_bytes(header[4:8], "little")
            if size > MAX_CHUNK_SIZE:
                sys.exit(f"Chunk at byte {total} claims {size:,} bytes, refusing")

            data = read_exact(resp, size)
            if len(data) < size:
                break  # connection ended mid-chunk: drop the partial chunk

            f.write(header)
            f.write(data)
            total += 8 + size
            chunks += 1

            if total >= next_report:
                mb_per_sec = total / (1024 * 1024) / max(time.time() - start, 1e-9)
                print(f"  {total / (1024 * 1024):,.0f} / {target_mb:,} MB ({mb_per_sec:,.1f} MB/s)",
                      flush=True)
                next_report += PROGRESS_EVERY

    part_path.replace(out_path)
    print(f"Done: {chunks:,} chunks, {total / (1024 * 1024):,.0f} MB -> {out_path}")


if __name__ == "__main__":
    main()
