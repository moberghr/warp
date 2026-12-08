#!/usr/bin/env python3
"""Breaks Linux RSS into parts (from the /__mem breakdown) and prints X-B deltas per part.

  python3 attribute.py results.jsonl [--tag attr] [--points idle-gc,load-gc,load-gc-trim]

Parts (MB, median over runs):
  images  mapped .dll/.so and other files (file-backed; shared page cache, reclaimable)
  jit     /memfd:doublemapper: JIT'd code, stubs, loader heaps (the runtime's W^X double mapping)
  stacks  thread stacks (touched pages)
  gc      the GC's region range (committed, touched)
  native  every other anonymous mapping + [heap]: glibc malloc arenas and the runtime's own native allocations
  other   what is left of VmRSS (kernel mappings etc.)
Also: malloc in use / free (mallinfo2), JIT methods, assemblies, threads, timers, physical PG connections.
"""
import argparse
import json
import statistics
from collections import defaultdict

MB = 1024  # values are kB


def parts(d):
    c = {k: v["rssKb"] for k, v in d["smaps"]["categories"].items()}
    rss = int(d["proc_VmRSS"].split()[0])
    p = {
        "RSS": rss,
        "images": c.get("img_dll", 0) + c.get("img_so", 0) + c.get("file_other", 0),
        "jit": c.get("jit_doublemap", 0),
        "stacks": c.get("stack_thread", 0) + c.get("stack_main", 0),
        "gc": c.get("gc_range", 0),
        "native": c.get("anon_other", 0) + c.get("malloc_brk", 0),
    }
    p["other"] = rss - sum(v for k, v in p.items() if k != "RSS")
    p["mallocUsed"] = d["malloc"]["inUseBytes"] // 1024
    p["mallocFree"] = d["malloc"]["freeBytes"] // 1024
    p["gcCommitted"] = d["gcCommitted"] // 1024
    p["gcHeap"] = (d["gcHeapSize"] if d["point"].endswith(("-gc", "-trim")) else d["gcTotalMemory"]) // 1024
    p["dlls"] = d["smaps"]["dllCount"] * MB
    p["jitMethods"] = d["jitMethods"] * MB
    p["threads"] = d["osThreads"] * MB
    p["timers"] = d["timers"] * MB
    p["pgConns"] = sum((d.get("pgConnections") or {}).values()) * MB
    return p


def label(r):
    return r["tag"]


def main():
    a = argparse.ArgumentParser()
    a.add_argument("file")
    a.add_argument("--tag")
    a.add_argument("--points", default="startup-gc,idle-gc,load,load-gc,load-gc-trim")
    a.add_argument("--base", default="B")
    args = a.parse_args()

    rows = [json.loads(x) for x in open(args.file)]
    rows = [r for r in rows if "smaps" in r and (not args.tag or r["tag"] in args.tag.split(","))]
    cells = defaultdict(list)
    names = defaultdict(set)
    for r in rows:
        cells[(label(r), r["variant"], r["point"])].append(parts(r))
        names[r["variant"]] |= set(r.get("assemblyNames", []))

    cols = ["RSS", "images", "jit", "stacks", "gc", "native", "other", "mallocUsed", "mallocFree", "gcCommitted", "gcHeap",
            "dlls", "jitMethods", "threads", "timers", "pgConns"]

    def med(ms, c):
        return statistics.median(m[c] for m in ms) / MB

    print("| set | variant | point | n | " + " | ".join(cols) + " |")
    print("|" + "---|" * (4 + len(cols)))
    for (lab, v, pt) in sorted(cells):
        if pt not in args.points.split(","):
            continue
        ms = cells[(lab, v, pt)]
        print(f"| {lab} | {v} | {pt} | {len(ms)} | " + " | ".join(f"{med(ms, c):.1f}" for c in cols) + " |")

    print()
    print(f"Deltas vs {args.base} (median of each, MB; counts as counts)")
    print("| set | variant | point | " + " | ".join(cols) + " |")
    print("|" + "---|" * (3 + len(cols)))
    for (lab, v, pt) in sorted(cells):
        if v == args.base or pt not in args.points.split(","):
            continue
        base = cells.get((lab, args.base, pt))
        if not base:
            continue
        ms = cells[(lab, v, pt)]
        print(f"| {lab} | {v}-{args.base} | {pt} | " + " | ".join(f"{med(ms, c) - med(base, c):+.1f}" for c in cols) + " |")

    print()
    for v in sorted(names):
        if v != args.base and args.base in names:
            print(f"assemblies in {v} not in {args.base} ({len(names[v] - names[args.base])}): "
                  + ", ".join(sorted(names[v] - names[args.base])))


if __name__ == "__main__":
    main()
