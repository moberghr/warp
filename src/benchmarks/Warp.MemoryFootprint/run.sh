#!/usr/bin/env bash
# Runs the whole memory-footprint matrix on a Linux host with Docker and python3 (no .NET SDK needed when
# the published builds are already under artifacts/, see "Builds" below). Every app runs in its own
# container (--cpus $CPUS --memory $MEMORY) against one PostgreSQL container, both on network memfoot-net.
#
#   src/benchmarks/Warp.MemoryFootprint/run.sh [phase ...]      (from the repo root)
#   phases: attr levers jit conserve r2r composite timing sweep cpus1 hf long (default: all)
#     hf      Warp (B, D, E) next to Hangfire (H, HD) with the same method
#     long    one idle point after 25 minutes (no load): the steady state that a forced GC hides
#     gcidle  D (and a B control) at 25 minutes idle under GC settings, with the GC's history recorded
#     attr    B, C, D with the full breakdown (smaps classes, malloc, JIT, connections) at every point
#     levers  one runtime/allocator/Warp setting at a time on D (and C), to confirm each attribution
#   env: PARALLEL (5) RUNS (3) IDLE (300) CPUS (2) MEMORY (1g) OUT (artifacts/mf-results/<host>-<date>, git-ignored)
#        NO_R2R=1: the JIT build only (no ReadyToRun builds; timing measures the JIT build only)
#
# Builds (artifacts/, built if missing — that needs the .NET 10 SDK and Node for the dashboard UI):
#   mf-jit                  framework-dependent, portable, JIT (tiered)            -> "jit"
#   mf-r2r-linux-<arch>     framework-dependent, PublishReadyToRun, not composite -> "r2r"
#   mf-r2rc-linux-<arch>    self-contained, PublishReadyToRunComposite (framework included) -> "r2r-composite"
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../../.." && pwd)
cd "$ROOT"
HERE=src/benchmarks/Warp.MemoryFootprint
ARCH=$(uname -m); case "$ARCH" in x86_64|amd64) RID=linux-x64 ;; aarch64|arm64) RID=linux-arm64 ;; *) echo "arch $ARCH?"; exit 1 ;; esac
PARALLEL=${PARALLEL:-5}; RUNS=${RUNS:-3}; IDLE=${IDLE:-300}; CPUS=${CPUS:-2}; MEMORY=${MEMORY:-1g}
OUT=${OUT:-artifacts/mf-results/$(hostname -s)-$(date +%Y%m%d-%H%M)}
PHASES=${*:-attr levers jit conserve r2r composite timing sweep cpus1 hf long gcidle}
mkdir -p "$OUT/logs"

JIT=${JIT:-artifacts/mf-jit}; R2R=${R2R:-artifacts/mf-r2r-$RID}; R2RC=${R2RC:-artifacts/mf-r2rc-$RID}
build() {
  local dir=$1; shift
  [ -f "$dir/Warp.MemoryFootprint.dll" ] && return
  # Own intermediate folder per build: a composite self-contained publish leaves component stubs in the shared
  # obj/<rid> that a later non-composite R2R publish copies instead of R2R images (startup then spins forever).
  dotnet publish "$HERE/Warp.MemoryFootprint.csproj" -c Release -o "$dir" -p:IntermediateOutputPath="obj/$(basename "$dir")/" "$@"
}
build "$JIT"
if [ "${NO_R2R:-0}" != 1 ]; then
  build "$R2R" -r "$RID" --self-contained false -p:PublishReadyToRun=true
  build "$R2RC" -r "$RID" --self-contained true -p:PublishReadyToRun=true -p:PublishReadyToRunComposite=true
  du -sk "$JIT" "$R2R" "$R2RC" > "$OUT/published-size-kb.txt"
fi

docker network inspect memfoot-net >/dev/null 2>&1 || docker network create memfoot-net >/dev/null
if ! docker inspect memfoot-pg >/dev/null 2>&1; then
  docker run -d --name memfoot-pg --network memfoot-net -p 127.0.0.1:56543:5432 -e POSTGRES_PASSWORD=postgres \
    postgres:18 -c max_connections=500 >/dev/null
fi
until docker exec memfoot-pg pg_isready -U postgres >/dev/null 2>&1; do sleep 1; done
docker pull -q mcr.microsoft.com/dotnet/sdk:10.0 >/dev/null

{ uname -a; nproc || true; free -m || true; docker version --format '{{.Server.Version}}' || true; uptime; } > "$OUT/host.txt" 2>&1 || true

drive() { python3 $HERE/driver.py --platform linux --cpus "$CPUS" --memory "$MEMORY" --parallel "$PARALLEL" \
  --idle "$IDLE" --migrate-pub "$JIT" --out "$OUT/results.jsonl" --logdir "$OUT/logs" "$@" 2>>"$OUT/driver.log"; }

for phase in $PHASES; do
  echo "[$(date +%T)] phase $phase"
  case $phase in
    attr)      drive --pub "$JIT" --build jit --tag attr --variants B,C,D --gc svr --runs "$RUNS" --threads --port-base 21100 ;;
    levers)
      # Each lever is one change against the same-shaped baseline (idle 60 s, then the load). Run LEVER_PAR at once.
      port=21200; n=0
      lever() { local tag=$1; shift; drive --tag "lv-$tag" --gc svr --runs 2 --idle 60 --parallel 3 --port-base $port "$@" & port=$((port + 10)); n=$((n + 1)); [ $((n % ${LEVER_PAR:-4})) -eq 0 ] && wait; true; }
      lever base    --pub "$JIT" --build jit --variants B,C,D
      lever r2r     --pub "$R2R" --build r2r --variants B,C,D
      lever tc0     --pub "$JIT" --build jit --variants B,C,D --env DOTNET_TieredCompilation=0
      lever pgo0    --pub "$JIT" --build jit --variants D --env DOTNET_TieredPGO=0
      lever arena2  --pub "$JIT" --build jit --variants B,C,D --env MALLOC_ARENA_MAX=2
      lever trim    --pub "$JIT" --build jit --variants D --env MALLOC_TRIM_THRESHOLD_=131072
      lever wx0     --pub "$JIT" --build jit --variants B,D --env DOTNET_EnableWriteXorExecute=0
      lever w4      --pub "$JIT" --build jit --variants D --env MF_WORKERS=4
      lever pool10  --pub "$JIT" --build jit --variants D --env MF_MAXPOOL=10
      lever gen0    --pub "$JIT" --build jit --variants D --env DOTNET_GCgen0size=0x400000
      lever conserve --pub "$JIT" --build jit --variants D --env DOTNET_GCConserveMemory=5
      lever wks     --pub "$JIT" --build jit --variants D --env DOTNET_gcServer=0
      wait ;;
    jit)       drive --pub "$JIT" --build jit --tag jit --variants B,C,D,E --gc wks,svr --runs "$RUNS" --threads --port-base 20000 ;;
    conserve)  drive --pub "$JIT" --build jit --tag cons --variants B,C,D,E --gc svr-conserve --runs 1 --port-base 20100 ;;
    r2r)       drive --pub "$R2R" --build r2r --tag r2r --variants B,D --gc wks,svr --runs "$RUNS" --port-base 20200 ;;
    composite) drive --pub "$R2RC" --build r2r-composite --apphost --tag r2rc --variants B,D --gc svr --runs "$RUNS" --port-base 20300 ;;
    timing)
      drive --pub "$JIT" --build jit --tag tjit --variants B,C,D,E,H,HD --gc svr --runs 5 --timing --parallel 1 --port-base 20400
      [ "${NO_R2R:-0}" = 1 ] && continue
      drive --pub "$R2R" --build r2r --tag tr2r --variants B,C,D,E --gc svr --runs 5 --timing --parallel 1 --port-base 20500
      drive --pub "$R2RC" --build r2r-composite --apphost --tag tr2rc --variants B,D --gc svr --runs 5 --timing --parallel 1 --port-base 20600 ;;
    sweep)
      # What moves D: worker count, prefetch, single-worker mode. Idle point shortened (settings, not time, are the variable).
      for s in MF_WORKERS=1 MF_WORKERS=4 MF_WORKERS=20 MF_WORKERS=100 MF_PREFETCH=100 MF_DISPATCHER=0; do
        drive --pub "$JIT" --build jit --tag "sw-${s//[^A-Za-z0-9]/}" --variants D --gc wks,svr --runs 2 --idle 60 --env "$s" --port-base 20700
      done ;;
    hf)        drive --pub "$JIT" --build jit --tag hf --variants B,C,D,E,H,HD --gc svr --runs "$RUNS" --threads --port-base 20900 ;;
    long)      drive --pub "$JIT" --build jit --tag long --variants B,C,D,E,H,HD --gc svr --runs 2 --idle 1500 --load 0 --parallel 12 --gc-events --port-base 21000 ;;
    gcidle)
      # Why an idle D keeps its gen0 committed: one setting at a time, 25 minutes idle, all at once (they idle).
      port=21300
      gi() { local tag=$1; shift; drive --pub "$JIT" --build jit --tag "gi-$tag" --gc svr --runs 1 --idle 1500 --load 0 --parallel 2 --gc-events --port-base $port "$@" & port=$((port + 10)); }
      gi datas0   --variants D --env DOTNET_GCDynamicAdaptationMode=0
      gi wks      --variants B,D --env DOTNET_gcServer=0
      gi gen0     --variants D --env DOTNET_GCgen0size=0x400000
      gi region1m --variants D --env DOTNET_GCRegionSize=0x100000
      gi conserve --variants D --env DOTNET_GCConserveMemory=5
      gi alloc1   --variants B --env MF_IDLEALLOC=40
      gi alloc8   --variants B --env MF_IDLEALLOC=40 --env MF_IDLEALLOC_THREADS=8
      gi retain10 --variants B --env MF_RETAIN=10 --env MF_IDLEALLOC=40
      wait ;;
    cpus1)     CPUS=1 drive --pub "$JIT" --build jit --tag cpu1 --variants B,D --gc default --runs 2 --idle 60 --port-base 20800 ;;
  esac
done

python3 $HERE/analyze.py "$OUT/results.jsonl" > "$OUT/summary.md" || true
echo "results in $OUT"
