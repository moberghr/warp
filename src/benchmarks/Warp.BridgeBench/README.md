# Bridge throughput

`Warp.BridgeBench` measures the SQS/SNS bridge (`Warp.Bridge.Aws`, `Warp.Core.Bridging`) against plain Warp, on
PostgreSQL and SQL Server. It changes nothing in Warp: listeners and sends are registered through the public API
(`AddSqsListener`, `UseAwsBridge`, `AddBridgeListener`, `AddBridgeSend`), and the broker is timed by decorating the
keyed `IBridgeBroker` registration.

## Brokers

- **`floci`**: the AWS package's own `SqsBridgeBroker` / `SnsBridgeBroker` against [Floci](https://hub.docker.com/r/floci/floci)
  (`floci/floci:2.5.0`, the tag the tests and the demo use), a local emulator. **Its latency is not SQS's**: a local
  container answers far faster than SQS over the network, so every emulator number is an upper bound on what a
  listener gets from AWS.
- **`mem`**: `MemoryBroker`, an in-process `IBridgeBroker` with no network: receive takes from a prefilled queue,
  acknowledge and send do nothing. It is the control, Warp's own ceiling.

## Modes

| Mode | What it measures |
|---|---|
| `receive` | A queue prefilled with N messages (as a Warp sender writes them: type, `warp-message-id`, `traceparent`), then a server with `--listeners` listeners on it (`--max` messages per receive). By default the server runs no worker (`RunWorker = false`), so the rate is receive + map + commit (job row + inbox row) + acknowledge alone; `--exec=true` adds `--workers` workers draining the jobs (empty handler). |
| `enqueue` | Plain Warp's publish of the same N messages: `--listeners` loops at once, each saving `--max` jobs per `SaveChanges`. The baseline for the receive commit (no inbox row, no source metadata, no received counters). |
| `drain` | N ordinary jobs with an empty handler, preloaded, then drained by `--workers` workers. |
| `send` | N jobs whose handler is the bridge send (`Send<T>().ToQueue`, or `--target=topic` for `ToTopic`, the topic having one queue subscribed with raw delivery), preloaded, then drained by `--workers` workers. |

Every run: a fresh database (`EnsureCreated`), a warm-up of 200 on a host of its own (on Floci, on a queue of its own:
a long poll left open when the warm-up host stops would otherwise take a batch of the measured backlog and hide it
for the visibility timeout), the warm-up's rows deleted, the backlog written with no server running, then the window.

## What is recorded

- Rates: N over the wall clock from starting the server (`*Rate`), and N between the first and last row's own
  timestamp (`*Steady`: `ReceivedMessage.ReceivedAt` for staged, the `Completed` job logs for executed).
- Commands and commits per message, counted from EF's diagnostic events for the whole process (the harness's own
  queries are tagged and left out). A command is one round trip; a commit is one more.
- The listener's commit: duration and command count of each save that inserts a `ReceivedMessage` row.
- Broker calls (`TimingBroker`): receive, acknowledge and send durations; per batch the gap from the receive returning
  to its acknowledge starting (map + stage + save + wake); with one listener, the time from an acknowledge to the next
  receive (the listener's bookkeeping between batches).
- Process CPU per message and the machine's load average.
- With `--capture=true`, commands by shape (verb and table) and commits by what they committed, to attribute extra
  writes on a path.

`map --n=N` times the mapper (`BridgeMappers.OneType<T>()`) alone, in process.

## Run it

Start a PostgreSQL, a SQL Server and Floci, set `BRIDGEBENCH_PG`, `BRIDGEBENCH_MSSQL` (connection strings without a
database: each run creates its own) and `BRIDGEBENCH_FLOCI` (the emulator's URL), then:

```bash
dotnet build -c Release src/benchmarks/Warp.BridgeBench/Warp.BridgeBench.csproj
bin=src/benchmarks/Warp.BridgeBench/bin/Release/net10.0/Warp.BridgeBench
$bin run --mode=receive --db=pg --broker=floci --listeners=2 --max=10 --n=30000 --out=results/r.json
$bin summarize --results=results --out=summary.md
```

Run each configuration several times and read the median with its spread; on a shared machine the spread is the
first thing to look at.

`matrix.py` runs the whole matrix (receive, enqueue, drain, send on both databases): one short calibration run per
configuration sizes N for a window of about 35 s, then `RUNS` measured runs (default 3), interleaved round by round.
It needs `BIN` (the published executable) and the three `BRIDGEBENCH_*` variables; it resumes where it stopped.
