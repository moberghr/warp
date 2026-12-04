#!/usr/bin/env python3
"""Summarises driver.py output: one row per (variant, GC mode, point), median and [min-max] over runs.

  python3 analyze.py results.jsonl [--platform linux|mac] [--tag lin]
"""
import argparse
import json
import statistics
from collections import defaultdict

POINTS = ["startup", "startup-gc", "idle", "idle-gc", "load", "load-gc"]
MB = 2 ** 20


def kb(v):
    return int(v.split()[0]) * 1024 if isinstance(v, str) else v


def metrics(d):
    m = {}
    if d["platform"] == "linux":
        m["RSS"] = kb(d.get("proc_VmRSS"))
        m["anon"] = kb(d.get("proc_RssAnon"))
        m["file"] = kb(d.get("proc_RssFile"))
        m["shmem"] = kb(d.get("proc_RssShmem"))
        # anon + shmem: memory only this process holds (shmem is the runtime's double-mapped JIT/loader
        # memory). File-backed pages are shared, reclaimable page cache and swing with host pressure.
        m["private"] = m["anon"] + m["shmem"]
    else:
        m["footprint"] = d.get("physFootprint")
        m["RSS"] = d.get("psRss")
    # Before a forced GC the last-GC numbers can be stale (or zero before the first GC): report the live
    # total (garbage included) there, and the post-GC heap size after one.
    m["heap"] = d["gcHeapSize"] if d["point"].endswith("-gc") else d["gcTotalMemory"]
    m["committed"] = d["gcCommitted"]
    m["threads"] = d["osThreads"]
    m["asm"] = d["assemblies"]
    return m


def fmt(values, scale):
    values = [v for v in values if v is not None]
    if not values:
        return "-"
    med = statistics.median(values) / scale
    lo, hi = min(values) / scale, max(values) / scale
    if len(values) == 1 or round(lo) == round(hi):
        return f"{med:.0f}"
    return f"{med:.0f} [{lo:.0f}-{hi:.0f}]"


def main():
    p = argparse.ArgumentParser()
    p.add_argument("file")
    p.add_argument("--tag")
    p.add_argument("--points", default=",".join(POINTS))
    a = p.parse_args()

    rows = [json.loads(x) for x in open(a.file)]
    if a.tag:
        rows = [r for r in rows if r["tag"] in a.tag.split(",")]
    cells = defaultdict(list)
    timing = defaultdict(list)
    for r in rows:
        label = r.get("build", "jit") + ("" if not r.get("env") else " " + " ".join(r["env"]))
        if r["platform"] == "linux" and str(r.get("cpus", "2")) != "2":
            label += f" cpus={r['cpus']}"
        if r["point"] == "timing":
            timing[(label, r["variant"], r["gcMode"])].append(r)
            continue
        cells[(label, r["variant"], r["gcMode"], r["point"])].append(metrics(r))

    platform = rows[0]["platform"]
    cols = ["private", "RSS", "anon", "file", "shmem"] if platform == "linux" else ["footprint", "RSS"]
    cols += ["heap", "committed", "threads", "asm"]
    print(f"| build | variant | GC | point | n | " + " | ".join(c + (" MB" if c not in ("threads", "asm") else "") for c in cols) + " |")
    print("|" + "---|" * (5 + len(cols)))
    for label in sorted({k[0] for k in cells}):
        for gc in sorted({k[2] for k in cells}):
            for v in "ABCDE":
                for pt in a.points.split(","):
                    ms = cells.get((label, v, gc, pt))
                    if not ms:
                        continue
                    vals = [fmt([m[c] for m in ms], 1 if c in ("threads", "asm") else MB) for c in cols]
                    print(f"| {label} | {v} | {gc} | {pt} | {len(ms)} | " + " | ".join(vals) + " |")

    if timing:
        print()
        print("| build | variant | GC | n | ready ms | first request ms | first job ms | RSS at first job MB |")
        print("|---|---|---|---|---|---|---|---|")
        for (label, v, gc), rs in sorted(timing.items()):
            fj = [r["firstJobMs"] for r in rs if r["firstJobMs"] >= 0]
            print(f"| {label} | {v} | {gc} | {len(rs)} | {fmt([r['readyMs'] for r in rs], 1)} | "
                  f"{fmt([r['firstRequestMs'] for r in rs], 1)} | {fmt(fj, 1)} | {fmt([metrics(r)['RSS'] for r in rs], MB)} |")


if __name__ == "__main__":
    main()
