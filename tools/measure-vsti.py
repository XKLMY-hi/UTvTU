"""Benchmark a trusted VST3 instrument using the Windows Release worker."""
import json
from pathlib import Path
from statistics import median
import subprocess
import sys
import tempfile
import time


def measure(exe, plugin, uid, voices):
    notes = [dict(Id=i*voices+k, Start=i*22050, End=(i+1)*22050,
                  Key=48+k, Velocity=0.7, Channel=0, Bus=0)
             for i in range(60) for k in range(voices)]
    request = json.dumps(dict(Path=str(plugin), Uid=uid, State=None, Notes=notes)).encode()
    with tempfile.TemporaryDirectory(dir=exe.parent) as folder:
        start = time.perf_counter()
        subprocess.run([str(exe), "--instrument-worker"], input=request,
                       cwd=folder, check=True, timeout=300)
        elapsed = time.perf_counter() - start
        stats = json.loads((Path(folder) / "result.json").read_bytes())
        del stats["State"]
        if stats["Peak"] <= 0 or stats["AudioSeconds"] != 32:
            raise ValueError("Silent or incomplete render")
        stats["WallMs"] = elapsed * 1000
        stats["Speed"] = stats["AudioSeconds"] / elapsed
        stats["MiB"] = stats.pop("PeakWorkingSet") / 2**20
        return stats


if __name__ == "__main__":
    _, app, vst, cid = sys.argv
    for count in (1, 8, 32):
        runs = [measure(Path(app).resolve(), Path(vst).resolve(), cid, count)
                for _ in range(3)]
        print(count, json.dumps(runs))
        print("median", {k: round(median(r[k] for r in runs), 3) for k in runs[0]},
              flush=True)
