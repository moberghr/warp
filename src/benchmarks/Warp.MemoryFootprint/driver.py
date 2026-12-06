#!/usr/bin/env python3
"""Drives the memory-footprint matrix: variant x GC mode x run, on macOS (host process) or Linux (container).

Each cell: recreate its own database, start the published app, then sample /__mem at
  startup      (after --settle seconds)            then a forced full GC -> startup-gc
  idle         (--idle seconds after start)        then a forced full GC -> idle-gc
  load         (after --load HTTP calls to /work; D/E also wait for every job to complete)
                                                   then a forced full GC -> load-gc
One JSON line per sample goes to --out. Cells run --parallel at a time, each on its own port and database.

  python3 driver.py --platform mac --variants B,C,D,E --gc wks,svr --runs 3 --out results.jsonl
"""
import argparse
import concurrent.futures as cf
import http.client
import json
import os
import subprocess
import sys
import threading
import time
import urllib.request

PG_HOST_CS = "Host=localhost;Port=56543;Username=postgres;Password=postgres;Database={db}"
PG_NET_CS = "Host=memfoot-pg;Port=5432;Username=postgres;Password=postgres;Database={db}"
IMAGE = "mcr.microsoft.com/dotnet/sdk:10.0"

GC_MODES = {
    # The Web SDK writes System.GC.Server=true into runtimeconfig, so "default" is Server GC (DATAS on in .NET 10).
    "default": {},
    "wks": {"DOTNET_gcServer": "0"},
    "svr": {"DOTNET_gcServer": "1"},
    "svr-conserve": {"DOTNET_gcServer": "1", "DOTNET_GCConserveMemory": "5"},
    "wks-conserve": {"DOTNET_gcServer": "0", "DOTNET_GCConserveMemory": "5"},
}

lock = threading.Lock()


def log(msg):
    with lock:
        print(f"[{time.strftime('%H:%M:%S')}] {msg}", file=sys.stderr, flush=True)


def get(port, path, timeout=60):
    with urllib.request.urlopen(f"http://127.0.0.1:{port}{path}", timeout=timeout) as r:
        return r.read().decode()


def post(port, path, timeout=120):
    req = urllib.request.Request(f"http://127.0.0.1:{port}{path}", method="POST", data=b"")
    with urllib.request.urlopen(req, timeout=timeout) as r:
        return r.read().decode()


def mac_footprint(pid):
    """macOS phys_footprint (what Activity Monitor's 'Memory' column shows), in bytes, or None."""
    try:
        out = subprocess.run(["footprint", "-p", str(pid)], capture_output=True, text=True, timeout=60).stdout
    except Exception:
        return None
    for line in out.splitlines():
        line = line.strip()
        if line.startswith("phys_footprint:") or "Footprint:" in line:
            parts = line.replace(",", "").split()
            for i, p in enumerate(parts):
                if p.replace(".", "", 1).isdigit() and i + 1 < len(parts):
                    unit = parts[i + 1].upper()
                    mult = {"B": 1, "KB": 1024, "MB": 1024 ** 2, "GB": 1024 ** 3}.get(unit)
                    if mult:
                        return int(float(p) * mult)
    return None


def ps_rss(pid):
    try:
        return int(subprocess.run(["ps", "-o", "rss=", "-p", str(pid)], capture_output=True, text=True).stdout.strip()) * 1024
    except Exception:
        return None


def docker_mem(name):
    try:
        out = subprocess.run(["docker", "stats", "--no-stream", "--format", "{{.MemUsage}}", name],
                             capture_output=True, text=True, timeout=60).stdout.strip()
        return out
    except Exception:
        return None


def pg_connections(db):
    """Physical server connections to this cell's database, by Npgsql application name and state."""
    q = f"select coalesce(nullif(application_name,''),'(app)') || '|' || coalesce(state,'?'), count(*) from pg_stat_activity where datname='{db}' group by 1"
    try:
        out = subprocess.run(["docker", "exec", "memfoot-pg", "psql", "-U", "postgres", "-Atc", q],
                             capture_output=True, text=True, timeout=60).stdout
        return {line.split("|")[0] + "/" + line.split("|")[1]: int(line.split("|")[2]) for line in out.splitlines() if line.count("|") == 2}
    except Exception:
        return None


def run_load(port, n, concurrency=8):
    counter = iter(range(n))
    clock = threading.Lock()

    def worker():
        conn = http.client.HTTPConnection("127.0.0.1", port, timeout=60)
        while True:
            with clock:
                i = next(counter, None)
            if i is None:
                break
            conn.request("GET", "/work")
            resp = conn.getresponse()
            resp.read()
            if resp.status != 200:
                raise RuntimeError(f"/work returned {resp.status}")
        conn.close()

    threads = [threading.Thread(target=worker) for _ in range(concurrency)]
    for t in threads:
        t.start()
    for t in threads:
        t.join()


class Cell:
    def __init__(self, a, variant, gc, run, port):
        self.a = a
        self.variant = variant
        self.gc = gc
        self.run = run
        self.port = port
        self.db = f"mf_{a.tag}_{variant}_{gc.replace('-', '_')}_{run}".lower()
        self.name = f"mf-{a.tag}-{variant}-{gc}-{run}".lower()
        self.proc = None
        self.t0 = None

    def env(self):
        e = dict(os.environ)
        e.update(GC_MODES[self.gc])
        e["MF_VARIANT"] = self.variant
        for kv in self.a.env or []:
            k, v = kv.split("=", 1)
            e[k] = v
        return e

    def migrate(self):
        if self.variant == "A":
            return
        pub = os.path.abspath(self.a.migrate_pub or self.a.pub)
        if self.a.platform == "linux":
            # Inside the SDK container, so a Linux host needs no .NET SDK of its own.
            subprocess.run(["docker", "run", "--rm", "--network", "memfoot-net", "-v", f"{pub}:/app:ro",
                            "-e", f"MF_VARIANT={self.variant}", "-e", f"MF_CS={PG_NET_CS.format(db=self.db)}",
                            IMAGE, "dotnet", "/app/Warp.MemoryFootprint.dll", "--migrate"],
                           check=True, capture_output=True, timeout=600)
            return
        e = self.env()
        e["MF_CS"] = PG_HOST_CS.format(db=self.db)
        subprocess.run(["dotnet", os.path.join(pub, "Warp.MemoryFootprint.dll"), "--migrate"],
                       env=e, check=True, capture_output=True, timeout=600)

    def start(self):
        e = self.env()
        if self.a.platform == "mac":
            e["MF_CS"] = PG_HOST_CS.format(db=self.db)
            e["ASPNETCORE_URLS"] = f"http://127.0.0.1:{self.port}"
            e["MF_BUILD"] = self.a.build
            exe = [os.path.join(self.a.pub, "Warp.MemoryFootprint")] if self.a.apphost else ["dotnet", os.path.join(self.a.pub, "Warp.MemoryFootprint.dll")]
            self.proc = subprocess.Popen(exe, env=e,
                                         stdout=subprocess.DEVNULL, stderr=open(f"{self.a.logdir}/{self.name}.log", "w"))
        else:
            subprocess.run(["docker", "rm", "-f", self.name], capture_output=True)
            cmd = ["docker", "run", "-d", "--name", self.name, "--network", "memfoot-net",
                   "--cpus", str(self.a.cpus), "--memory", self.a.memory,
                   "-p", f"127.0.0.1:{self.port}:8080", "-v", f"{os.path.abspath(self.a.pub)}:/app:ro",
                   "-e", f"MF_VARIANT={self.variant}", "-e", f"MF_CS={PG_NET_CS.format(db=self.db)}",
                   "-e", "ASPNETCORE_URLS=http://+:8080"]
            for k, v in GC_MODES[self.gc].items():
                cmd += ["-e", f"{k}={v}"]
            for kv in self.a.env or []:
                cmd += ["-e", kv]
            cmd += ["-e", f"MF_BUILD={self.a.build}"]
            cmd += [IMAGE] + (["/app/Warp.MemoryFootprint"] if self.a.apphost else ["dotnet", "/app/Warp.MemoryFootprint.dll"])
            subprocess.run(cmd, check=True, capture_output=True)
        self.t0 = time.time()
        deadline = time.time() + 180
        while time.time() < deadline:
            try:
                get(self.port, "/", timeout=5)
                return
            except Exception:
                time.sleep(0.05)
        raise RuntimeError(f"{self.name} did not start")

    def stop(self):
        if self.a.platform == "mac":
            if self.proc:
                self.proc.terminate()
                try:
                    self.proc.wait(30)
                except subprocess.TimeoutExpired:
                    self.proc.kill()
        else:
            subprocess.run(["docker", "rm", "-f", self.name], capture_output=True)

    def sample(self, point, body=None, extra=None):
        snap = json.loads(body if body is not None else get(self.port, "/__mem"))
        snap.update({
            "point": point, "gcMode": self.gc, "build": self.a.build, "cpus": self.a.cpus, "run": self.run, "platform": self.a.platform, "tag": self.a.tag,
            "elapsed": round(time.time() - self.t0, 1), "env": self.a.env or [],
        })
        if self.a.platform == "mac":
            snap["psRss"] = ps_rss(self.proc.pid)
            snap["physFootprint"] = mac_footprint(self.proc.pid)
        else:
            snap["dockerMem"] = docker_mem(self.name)
            snap["pgConnections"] = pg_connections(self.db)
            if self.a.threads:
                snap["threadNames"] = json.loads(get(self.port, "/__threads"))
        if self.a.events:
            # Since the previous point (reset on read): JIT method loads and allocation ticks.
            snap["events"] = json.loads(get(self.port, "/__events?reset=true&top=150"))
        if extra:
            snap.update(extra)
        with lock:
            with open(self.a.out, "a") as f:
                f.write(json.dumps(snap) + "\n")
        log(f"{self.name} {point}: ws={snap['workingSet'] / 2**20:.1f}MB heap={snap['gcHeapSize'] / 2**20:.1f}MB "
            f"committed={snap['gcCommitted'] / 2**20:.1f}MB threads={snap['osThreads']}")

    def wait_until(self, seconds_since_start):
        remaining = self.t0 + seconds_since_start - time.time()
        if remaining > 0:
            time.sleep(remaining)

    def execute(self):
        try:
            self.migrate()
            self.start()
            if self.a.timing:
                # Time to the first request (recorded by the app) and, for C..E, to the first job completed
                # (the handler records it; C has no worker, so only the publish is timed there).
                get(self.port, "/work")
                deadline = time.time() + 120
                while self.variant in ("D", "E", "H", "HD") and time.time() < deadline:
                    if json.loads(get(self.port, "/__mem"))["firstJobMs"] >= 0:
                        break
                    time.sleep(0.02)
                self.sample("timing")
                return
            self.wait_until(self.a.settle)
            self.sample("startup")
            self.sample("startup-gc", post(self.port, "/__gc"))
            if self.a.idle > 0:
                self.wait_until(self.a.idle)
                self.sample("idle")
                self.sample("idle-gc", post(self.port, "/__gc"))
            if self.a.load > 0:
                started = time.time()
                run_load(self.port, self.a.load)
                drained = None
                if self.variant in ("D", "E", "H", "HD"):
                    deadline = time.time() + 600
                    while time.time() < deadline:
                        if get(self.port, "/__pending").strip() == "0":
                            drained = round(time.time() - started, 1)
                            break
                        time.sleep(0.5)
                self.sample("load", extra={"loadSeconds": round(time.time() - started, 1), "drainedAfter": drained})
                self.sample("load-gc", post(self.port, "/__gc"))
                if self.a.platform == "linux":
                    self.sample("load-gc-trim", post(self.port, "/__trim"))
        except Exception as ex:
            log(f"{self.name} FAILED: {ex!r}")
        finally:
            self.stop()


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--platform", choices=["mac", "linux"], default="mac")
    p.add_argument("--variants", default="B,C,D,E")
    p.add_argument("--gc", default="wks,svr")
    p.add_argument("--runs", type=int, default=3)
    p.add_argument("--settle", type=int, default=30)
    p.add_argument("--idle", type=int, default=300, help="seconds since start for the idle point; 0 skips it")
    p.add_argument("--load", type=int, default=2000)
    p.add_argument("--parallel", type=int, default=5)
    p.add_argument("--cpus", default="2")
    p.add_argument("--memory", default="1g")
    p.add_argument("--env", action="append", help="extra KEY=VALUE for the app (e.g. MF_WORKERS=4)")
    p.add_argument("--threads", action="store_true", help="linux: record thread names")
    p.add_argument("--events", action="store_true", help="run with MF_EVENTS=1 and record JIT/allocation events per point")
    p.add_argument("--gc-events", action="store_true", help="run with MF_EVENTS=gc: the GC's history (gen0 budget, heaps) per point")
    p.add_argument("--tag", default="r")
    p.add_argument("--build", default="jit", help="label for the published build (jit, r2r, r2r-composite)")
    p.add_argument("--apphost", action="store_true", help="run the apphost (self-contained publish) instead of `dotnet x.dll`")
    p.add_argument("--timing", action="store_true", help="startup-timing run: first request, first job, then stop")
    p.add_argument("--pub", required=True)
    p.add_argument("--out", required=True)
    p.add_argument("--migrate-pub", help="framework-dependent build used for --migrate on this host (default --pub)")
    p.add_argument("--logdir", default=".")
    p.add_argument("--port-base", type=int, default=18100)
    a = p.parse_args()
    if a.events:
        a.env = (a.env or []) + ["MF_EVENTS=1"]
    elif a.gc_events:
        # GC history only (gen0 budget and heap count per GC), recorded at every point.
        a.env = (a.env or []) + ["MF_EVENTS=gc"]
        a.events = True

    cells = []
    port = a.port_base
    for run in range(1, a.runs + 1):
        for gc in a.gc.split(","):
            for v in a.variants.split(","):
                cells.append(Cell(a, v, gc, run, port))
                port += 1

    log(f"{len(cells)} cells, {a.parallel} at a time")
    with cf.ThreadPoolExecutor(a.parallel) as ex:
        futures = []
        for i, c in enumerate(cells):
            futures.append(ex.submit(c.execute))
        for f in futures:
            f.result()
    log("done")


if __name__ == "__main__":
    main()
