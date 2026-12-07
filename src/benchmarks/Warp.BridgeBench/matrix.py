# Runs the bridge benchmark matrix: a calibration pass (one short run per configuration) sizes N for a ~35 s
# window, then RUNS measured runs per configuration, interleaved round by round so machine load spreads evenly.
import json, os, subprocess, sys, math
BIN = os.environ["BIN"]
RUNS = int(os.environ.get("RUNS", "3"))
OUT = sys.argv[1] if len(sys.argv) > 1 else "results"
WINDOW = 35
configs = []
for db in ["pg", "mssql"]:
    for broker in ["mem", "floci"]:
        for l in [1, 2, 4]:
            for m in [1, 10]:
                configs.append(dict(mode="receive", db=db, broker=broker, listeners=l, max=m))
        configs.append(dict(mode="receive", db=db, broker=broker, listeners=1, max=10, exec="true"))
    for l, m in [(1, 1), (1, 10), (4, 10)]:
        configs.append(dict(mode="enqueue", db=db, broker="mem", listeners=l, max=m))
    configs.append(dict(mode="drain", db=db, broker="mem", workers=20))
    configs.append(dict(mode="drain", db=db, broker="mem", workers=50))
    configs.append(dict(mode="send", db=db, broker="mem", workers=20))
    configs.append(dict(mode="send", db=db, broker="floci", workers=20))
    configs.append(dict(mode="send", db=db, broker="floci", workers=50))
    configs.append(dict(mode="send", db=db, broker="floci", workers=20, target="topic"))

def name(c):
    return "-".join(f"{k}{v}" for k, v in c.items())

def run(c, n, out):
    args = [BIN, "run", f"--n={n}", f"--out={out}"] + [f"--{k}={v}" for k, v in c.items()]
    with open(out + ".log", "w") as log:
        p = subprocess.run(args, stdout=log, stderr=subprocess.STDOUT)
    if p.returncode != 0:
        print("FAILED", name(c), flush=True)
        return None
    return json.load(open(out))

os.makedirs(OUT + "/calibration", exist_ok=True)
sizes_file = OUT + "/sizes.json"
sizes = json.load(open(sizes_file)) if os.path.exists(sizes_file) else {}
for c in configs:
    key = name(c)
    if key in sizes:
        continue
    probe = 1000 if c.get("max") == 1 else 4000
    r = run(c, probe, f"{OUT}/calibration/{key}.json")
    if r is None:
        continue
    rt = min(x for x in [r["stagedSteady"] if c["mode"] != "send" and c["mode"] != "drain" else None, r["executedSteady"]] if x)
    sizes[key] = max(2000, int(math.ceil(rt * WINDOW / 1000.0)) * 1000)
    json.dump(sizes, open(sizes_file, "w"), indent=1)
    print("calibrated", key, round(rt), "->", sizes[key], flush=True)

for i in range(1, RUNS + 1):
    for c in configs:
        key = name(c)
        out = f"{OUT}/run{i}/{key}.json"
        if key not in sizes or os.path.exists(out):
            continue
        os.makedirs(os.path.dirname(out), exist_ok=True)
        r = run(dict(c, run=i), sizes[key], out)
        if r:
            print("run", i, key, "staged", r["stagedSteady"] and round(r["stagedSteady"]), "executed", r["executedSteady"] and round(r["executedSteady"]), "load", r["loadAverage"], flush=True)
