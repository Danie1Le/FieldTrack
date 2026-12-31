# FieldTrack

[![CI](https://github.com/Danie1Le/FieldTrack/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/Danie1Le/FieldTrack/actions/workflows/ci.yml) [![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

**Live demo: [danie1le.github.io/FieldTrack](https://danie1le.github.io/FieldTrack/)**. It is the real dashboard on
simulated data running inside your browser, with no server behind it
([ADR 0008](docs/adr/0008-browser-demo-on-github-pages.md)). Its numbers are not measurements; those are in the video
below and on the [results page](docs/RESULTS.md).

Real-time monitoring of field equipment and vehicles. Devices report their position and sensor values over MQTT; the
platform stores every Reading, evaluates Alert Rules (Geofence exit or enter, sensor thresholds with Hysteresis, Offline
Devices) inside the same transaction, and pushes Asset Status and Alerts live to a map dashboard.



https://github.com/user-attachments/assets/5e0800b9-6c3c-4b23-8993-7e317073128e


*A 20-second demo recorded from the real dashboard while the demo Scenario runs. The map tiles are left out of the recording. If the player does not load, open the [MP4 with sound](docs/media/fieldtrack-demo.mp4).*

Watch the [full 80-second film](https://danie1le.github.io/FieldTrack/media/fieldtrack-film.mp4).

Every Device here is simulated. The simulator also drives the benchmarks behind the numbers on the
[results page](docs/RESULTS.md).

The vocabulary (Asset, Device, Reading, Boot, Coverage gap, ...) is defined in [GLOSSARY.md](GLOSSARY.md), and the
decisions behind the design are in [docs/adr](docs/adr). The specs are GitHub issues:
[#21](https://github.com/Danie1Le/FieldTrack/issues/21) for the platform,
[#182](https://github.com/Danie1Le/FieldTrack/issues/182) for Ask FieldTrack,
[#211](https://github.com/Danie1Le/FieldTrack/issues/211) for the Browser demo and
[#227](https://github.com/Danie1Le/FieldTrack/issues/227) for the hardening pass. What is done and what is open is in
[#307](https://github.com/Danie1Le/FieldTrack/issues/307). [docs/SPEC.md](docs/SPEC.md) is the original proposal that #21 replaced.

## Cloud demo

The whole stack ran once on Azure: Container Apps for the API, broker, dashboard and simulator, PostgreSQL Flexible
Server, Key Vault and Application Insights. Terraform built it from empty from a GitHub Actions button and destroyed it
afterwards. `terraform apply` took 12 min 19 s for 31 resources, and the dashboard was healthy 11 s later. From a laptop
publishing over MQTT on `wss`, 200 of 200 Alerts reached the benchmark's own SignalR client on that laptop with p95
165 ms, against 97 ms on the local stack.

[![The control room on Azure during the demo Scenario, with three Alerting Assets and their Alerts in the feed](docs/media/azure-control-room.png)](docs/DEPLOY-AZURE.md#what-it-looked-like)

The stack no longer exists. [docs/DEPLOY-AZURE.md](docs/DEPLOY-AZURE.md) explains how to run the session again on your
own subscription, and [docs/RESULTS.md](docs/RESULTS.md#azure-demo) has the numbers and what was not measured.

## Architecture

```mermaid
flowchart LR
    sim["Simulator<br/>(fleet file, Scenarios, bench)"] -- "MQTT 5, QoS 1<br/>fieldtrack/v1/devices/{serial}/telemetry" --> mq[Mosquitto]
    mq --> ingest
    subgraph api["API host (ASP.NET Core 10)"]
        ingest["Ingest worker<br/>COPY batch, rules, commit, then PUBACK"]
        rest["REST controllers"]
        hub["SignalR hub /hubs/live"]
    end
    ingest --> pg[("PostgreSQL 16 + PostGIS 3.6<br/>Readings partitioned by day")]
    rest --> pg
    ingest -- "after commit" --> hub
    web["Angular dashboard<br/>(nginx, proxies /api)"] --> rest
    web <--> hub
    api -- OTLP --> lgtm["Grafana LGTM<br/>metrics, traces, logs"]
```

- **Ingest** ([ADR 0004](docs/adr/0004-copy-ingest-with-ack-after-commit.md)): batches of up to 1,000 Readings or 25 ms,
  binary COPY into a stage table, one statement that stores the new Readings, rule evaluation, commit, and only then
  the MQTT PUBACKs. A crash before commit means the broker redelivers; a crash after it leaves nothing undone.
- **Reading identity** ([ADR 0001](docs/adr/0001-reading-identity.md)): Device, Boot and Sequence number. A Reading key
  table beside the day-partitioned Readings ([ADR 0003](docs/adr/0003-partitioned-readings-with-key-table.md)) drops
  redelivered copies and counts identical and conflicting duplicates.
- **Rules** ([ADR 0005](docs/adr/0005-rules-evaluated-in-ingest-transaction.md)): a pure Domain evaluator, persisted
  rule state per Alert Rule and Asset, Alerts raised only on a clear-to-breached transition, an Offline sweep every second.
- **Auth** ([ADR 0002](docs/adr/0002-identity-with-own-jwts.md)): ASP.NET Core Identity, JWTs the API signs itself,
  rotating refresh tokens, Admin and Operator roles, a Demo Operator for visitors.

| Folder | What it holds |
|---|---|
| `src/FieldTrack.Domain` | Entities and the rule evaluator, no infrastructure dependencies |
| `src/FieldTrack.Infrastructure` | EF Core context and migrations, the COPY ingest writer, MQTT, CSV export |
| `src/FieldTrack.Api` | REST controllers, SignalR hub, ingest worker, Offline sweep, partition job, auth |
| `src/FieldTrack.Simulator` | Device simulator, `seed`, `demo` and `bench` commands, fleet files and Scenarios |
| `web` | Angular 22 dashboard (Leaflet map, Alert feed, Asset history, Admin screens) |
| `bench` | k6 load test, compose layers for benchmarks, curated results |
| `tests` | Unit tests (Domain, simulator) and integration tests (Testcontainers) |

## Run it locally

Needs Docker (Docker Desktop on Windows or macOS) and, for the simulator, the .NET 10 SDK.

1. Copy [`.env.example`](.env.example) to `.env`, which compose reads and git ignores, and fill in the signing key and the
   Admin's temporary password. The file says how to make a key, what a password needs, and how to turn on demo mode and
   Ask FieldTrack. While a required setting is missing, compose stops and names it.

   ```sh
   cp .env.example .env
   ```

2. Start everything:

   ```sh
   docker compose up --build -d
   ```

   | Service | Address |
   |---|---|
   | Dashboard | http://localhost:8081 |
   | API, health, API docs | http://localhost:8080/health, http://localhost:8080/scalar/v1 |
   | MCP server (read-only tools, needs demo mode) | http://localhost:8082/mcp |
   | Ask FieldTrack (needs a model) | `POST http://localhost:8080/ask`, `GET /ask/status` |
   | Grafana (metrics, traces, logs) | http://localhost:3000 |
   | MQTT broker | localhost:1883 |

   Every port is bound to 127.0.0.1 only. `docker compose down -v` stops the stack and deletes its data.

   If the sign-in page keeps saying that the server is not answering, `docker compose logs api` shows why. A signing key
   that is too short or an Admin password that breaks the rules is named there.

3. Run the demo. The simulator does not read `.env`, so set the Admin's variables in the same terminal first:

   ```sh
   # Bash
   export FIELDTRACK_ADMIN_EMAIL='admin@example.com' FIELDTRACK_ADMIN_TEMPORARY_PASSWORD='<the one in .env>' FIELDTRACK_ADMIN_PASSWORD='<a new one>'
   # PowerShell
   $env:FIELDTRACK_ADMIN_EMAIL='admin@example.com'; $env:FIELDTRACK_ADMIN_TEMPORARY_PASSWORD='<the one in .env>'; $env:FIELDTRACK_ADMIN_PASSWORD='<a new one>'
   ```

   ```sh
   dotnet run --project src/FieldTrack.Simulator -- demo --fleet src/FieldTrack.Simulator/fleets/demo.json --scenario src/FieldTrack.Simulator/fleets/demo-scenario.json --rate 5 --duration 300
   ```

   With the temporary password set, the simulator replaces it with the new one itself, which saves you a trip to the
   dashboard before the demo can start. Both passwords need at least 6 characters with an upper-case letter, a lower-case
   letter, a digit and a symbol, and they must differ. If the command says it cannot reach the API, the stack is still
   starting: run it again.

4. Open http://localhost:8081 and sign in as the Admin with the new password. The map is live, and the first Alert appears
   about 25 seconds into the run. The [demo script](#demo-script) lists what happens when.

Running step 3 again is safe. The temporary password no longer works, so the simulator signs in with the new one, and you
can leave `FIELDTRACK_ADMIN_TEMPORARY_PASSWORD` out from then on. While it is set and neither password is right, the
simulator waits 16 minutes before it retries; press Ctrl+C and correct them.

### Coming back

After a reboot the containers stay stopped, but their data is kept. Start Docker, then from the repo root:

```sh
docker compose up -d
dotnet run --project src/FieldTrack.Simulator -- run --fleet src/FieldTrack.Simulator/fleets/demo.json --scenario src/FieldTrack.Simulator/fleets/demo-scenario.json --rate 5 --fault-rate 2 --coverage-gap-rate 1
```

Until the simulator runs, Assets read Offline: nothing else sends Readings, and an Asset is Offline after 120 seconds
without one. An Asset with an Active Alert reads Alerting instead, with an Offline mark beside its name.

`run` needs no password, and the Geofence and Alert Rules that `demo` created are still in the database. Without
`--duration` it publishes until you press Ctrl+C. The Scenario plays once; the two rates then keep adding random Faults
and Coverage gaps, counted per Device per hour. Sign in with the password you chose, not the one in `.env`.

Always start the simulator from the same folder. It counts each Device's Boots in `simulator-state.json` there, and
without that file it starts again at Boot 1. Readings stored under those Boots in the last 8 days make the new ones
duplicates. The other new ones are stored and the Asset looks healthy, but Threshold and Geofence rules skip them and
raise no Alerts. That ends 8 days after the last Reading those rules evaluated, or earlier if the Boot number passes the
old one.

If you lost the file, add `--first-boot clock` to the next start: a Device that the file does not know then starts above
every earlier Boot. If the simulator has already run without the old file, delete the new `simulator-state.json` first,
because the option changes nothing for a Device that the file knows.

### Seed and run by hand

To replace the temporary password yourself, sign in at http://localhost:8081 as the Admin before you start the simulator.
The first sign-in asks you to replace it. Then set the variables from step 3 without `FIELDTRACK_ADMIN_TEMPORARY_PASSWORD`.

`seed` creates the demo fleet and `run` publishes telemetry for it. They add no Geofence and no Alert Rules, so no Alert
appears until you create a rule in the dashboard or run `demo`.

```sh
dotnet run --project src/FieldTrack.Simulator -- seed --fleet src/FieldTrack.Simulator/fleets/demo.json
dotnet run --project src/FieldTrack.Simulator -- run --fleet src/FieldTrack.Simulator/fleets/demo.json --rate 5
```

`dotnet run --project src/FieldTrack.Simulator` with no arguments prints every command and option.

### Tests

```sh
dotnet build                 # warnings are errors
dotnet test                  # unit + integration tests; Docker must be running (Testcontainers)
cd web && npm ci && npx ng test --watch=false
```

CI runs these, an 80% line-coverage gate on the Domain, and a Playwright smoke test against the compose stack on every
pull request.

## Demo script

The demo Scenario ([`fleets/demo-scenario.json`](src/FieldTrack.Simulator/fleets/demo-scenario.json)) shows an Overheat,
a Geofence exit, an Offline Device and a Coverage gap backlog on the dashboard within five minutes. Step 3 of
[Run it locally](#run-it-locally) runs it.

`demo` seeds the fleet, adds the Geofence "North yard", the Asset Groups "Haul fleet" and "Power site", and five Alert Rules (two
Overheat thresholds, a Geofence exit, an Offline rule and a low-fuel rule on Haul fleet that the demo never breaches; any that exist are
skipped by name), then runs the Scenario: five Devices, one Reading per second each. Open http://localhost:8081 and watch:

| Time | What happens | What the dashboard shows |
|---|---|---|
| ~0:25 | Haul truck 2 drives out of North yard | Geofence exit Alert in the feed; North yard is drawn on the map |
| ~1:50 | Haul truck 1 overheats (engine temperature ramps to 120 °C) | Critical Threshold Alert; the Asset's temperature turns red |
| 1:00-3:30 | Excavator 1 is powered off for 150 s | Last seen counts up; the Asset moves to Offline at 3:00 and back to Normal when it returns on a new Boot |
| 2:00-4:30 | Generator 1 loses coverage for 150 s and overheats meanwhile | Offline Alert at 3:00 (60 s rule). When coverage returns, the backlog arrives: the Offline Alert clears, and the Overheat the Generator suffered while unseen appears in History tagged From backlog, raised and Cleared at the Device times it happened |

Excavator 1 has no Offline rule on purpose: an Active Offline Alert ranks an Asset as Alerting, so only an Asset without
one shows the Offline status.
Run it on a fresh stack (`docker compose down -v` first) for the cleanest feed; the simulator keeps each Device's Boot
in `simulator-state.json` in the working directory.

## Ask FieldTrack

Ask FieldTrack is a chat panel in the control room. You ask about the fleet in plain words ("Which Assets have an
Active Alert right now?") and get an answer, with the tool calls the agent made listed under it. The agent runs in the
API (`POST /ask`) on a local model served by Ollama. Its tools come from the FieldTrack MCP server
(`src/FieldTrack.Mcp`, http://localhost:8082/mcp), which reads the REST API as the Demo Operator. Its HTTP client
refuses every method except GET, apart from sign-in and refresh, so the agent cannot change anything. Other MCP
clients, such as Claude Desktop, can use the same tools.

[![Ask FieldTrack: a question typed into the control room's Ask panel and answered from live data, with the tool calls listed under the answer, then the measured scores](docs/media/ask-fieldtrack.jpg)](docs/media/ask-fieldtrack.mp4)

*A 22-second video. The map and the answer were recorded from a local stack running the demo Scenario, with qwen3:8b
answering through Ollama. The wait for the model is cut, and the cut is marked on screen. The feed shows three Active
Alerts but the answer names two Assets, because Generator 1's offline Alert closed before the agent read the Alerts.
Click the image for the
[MP4 with sound](docs/media/ask-fieldtrack.mp4). The scores at the end come from the runs described below.*

To turn it on, uncomment demo mode and the two Ask variables in `.env` (see [Run it locally](#run-it-locally)), then pull the
model and build the variant with the larger context window that the benchmark used:

```sh
ollama pull qwen3:8b
ollama create qwen3:8b-ctx6144 -f bench/ask/Modelfile   # then set FIELDTRACK_ASK_MODEL=qwen3:8b-ctx6144
docker compose up --build -d
```

The Ask button appears in the control room header once `GET /ask/status` reports Ask on. With no model set, Ask is off
and the panel stays hidden.

Without Ollama on the host, the optional `ollama` Compose profile runs it in a container on an NVIDIA GPU (Docker needs
GPU support: the NVIDIA Container Toolkit on Linux, WSL 2 on Docker Desktop; without it the profile fails to start).
Set `FIELDTRACK_ASK_ENDPOINT=http://ollama:11434/v1`, then:

```sh
docker compose --profile ollama up --build -d
docker compose exec ollama ollama pull qwen3:8b
```

The profile is off unless named, so a plain `docker compose up` and CI never start it. The benchmark below used Ollama
on the host.

`bench ask` ([how to run it](#bench-ask)) grades the agent on 50 questions against SQL ground truth from a frozen demo
database, then asks the same questions with no tools as a baseline. On the laptop's RTX 2070 Super, with qwen3:8b and a
6,144-token context, the agent answered 27 of 50 correctly (54.0%) and the same model without tools 2 of 50 (4.0%).
17 of the agent's 50 answers could not be graded and count as wrong: 8 were stopped at the 120 s time limit and 9
lacked the final `ANSWER:` line. Its median answer took 55.5 s. Its p95 was 120.0 s, which is the time limit itself,
because of those 8 stopped questions. Each answer cost $0.
The same run on gpt-5-mini (Azure OpenAI) got 49 of 50 (98.0%) with tools and 1 of 50 (2.0%) without, with a median
answer time of 10.4 s and a p95 of 21.6 s, network to Azure included. It was one run, and its cost per answer is not
known yet: the JSON's $0 is a price passed as 0, and the real figure will come from Azure Cost Management.
This is not a model-only comparison: qwen3:8b ran locally in a 6,144-token window (9 prompts truncated), gpt-5-mini in the
cloud with no such limit. The truncation count is from Ollama's server log, not the run JSON.
[RESULTS.md](docs/RESULTS.md#ask-fieldtrack) has the scores by category, the command and the limits of the result.

## Benchmarks

Headline numbers and their raw JSON: [docs/RESULTS.md](docs/RESULTS.md). Every `bench` run writes a JSON file to
`bench/results/` with the metrics and the environment (git SHA, CPU, RAM, OS, Docker limits, Postgres settings, image
tags). A bench refuses a working tree with uncommitted changes, so the SHA identifies the code measured. Exit code 3
means the run finished but missed its bar.

Benchmarks run against a compose stack with the bench layer (commit timestamps on, larger `shared_buffers`, `$SYS`
broker counters every second). Start each from an empty database. The Admin's temporary password in `.env` must be
replaced before the first bench. These stacks have no dashboard, so send `POST /auth/change-password` from the API docs at
http://localhost:8080/scalar/v1, then export the new password as below. The benchmark commands are for Bash; on Windows,
use Git Bash.

```sh
docker compose down -v
docker compose -f docker-compose.yml -f bench/docker-compose.bench.yml up --build -d postgres mosquitto api
export FIELDTRACK_ADMIN_EMAIL=... FIELDTRACK_ADMIN_PASSWORD=...
bench() { dotnet run --project src/FieldTrack.Simulator -c Release -- bench "$@" --compose-project fieldtrack; }
```

`--compose-project` is required: it is the compose project name (`docker compose ls`; by default the repo folder's name,
lower-case) and the bench uses it to find the containers it kills and queries. `--api`, `--db` and `--mqtt-port` point
at remapped ports.

| Command | Measures | Bar |
|---|---|---|
| `bench throughput --fleet src/FieldTrack.Simulator/fleets/bench.json` | 2,000 Readings/s for 10 min over 200 Devices: achieved rate, ingest latency (commit time minus publish), broker backlog, loss | rate within 2%, ingest p95 < 200 ms, flat backlog, nothing lost |
| `bench flood --fleet .../bench.json` | Publishes flat out for 60 s; reports what ingest absorbed | reported |
| `bench crash --fleet .../bench.json` | 500 Readings/s for 10 min while `docker kill` hits the API container 10 times | 0 missing, 0 duplicates |
| `bench duplicates --fleet .../bench.json` | 10,000 Readings, then the identical bytes again | stored 10,000, key conflicts 10,000 |
| `bench seed-history --fleet .../bench.json`, then `bench geofence` and `bench history` | 1.08 M Readings over 30 days; Geofence count with and without the GiST index; one Asset's 24 h, partitioned vs not (cold and warm median of 10) | geofence < 50 ms warm with the index; history reported |
| `bench alert-latency --fleet src/FieldTrack.Simulator/fleets/alerts.json` | 200 Threshold breaches, publish to SignalR receive on one clock | p95 < 500 ms |
| `bench offline --fleet .../alerts.json` | Scenario of long and short Power offs and Coverage gaps against a 20 s Offline rule | every long dropout detected within rule + 2 s, 0 false alarms |
| `bench hysteresis --fleet .../alerts.json` | Noisy temperatures against two rules at once, Hysteresis 0 and 8 | fewer false Alerts with Hysteresis; every Fault alerts |
| `bench ask` | Ask FieldTrack's answers to the questions in `bench/ask/questions.json`, graded against SQL ground truth: accuracy overall and by category, tool-call validity, answer time p50/p95, tokens and $ per answer | Readings and Alerts unchanged during the run; accuracy reported |

Use a fresh stack (`down -v`) between the telemetry, query and alert groups: insert cost grows with the table, the query
benches need an empty `readings` table, and alert benches leave their rules behind.

`bench alert-latency` can also run against a deployed Azure demo, publishing over `wss` and listening through the
dashboard's proxy. The other benches need the local broker and database. The steps are in
[DEPLOY-AZURE.md](docs/DEPLOY-AZURE.md#5-measure).

**API load test (k6).** 50 Operators for 5 minutes against the dashboard API while the simulator runs at demo rate; bar
p95 < 150 ms and < 0.1% failed. The steps are at the top of [`bench/k6/dashboard.js`](bench/k6/dashboard.js); the stack
uses `bench/docker-compose.k6.yml` and needs the Demo Operator variables set.

### bench ask

`bench ask` grades the Ask agent through the real `POST /ask`, on a frozen stack: the demo Assets, Asset Groups, Geofence
and Alert Rules, 30 days of history from `bench seed-history`, and nothing publishing. It needs demo mode and Ask on in `.env`
(`FIELDTRACK_DEMO_*`, `FIELDTRACK_ASK_ENDPOINT`, `FIELDTRACK_ASK_MODEL`) and the model running (`ollama pull qwen3:8b`,
then `ollama create qwen3:8b-ctx6144 -f bench/ask/Modelfile` for the context window the
[recorded run](docs/RESULTS.md#ask-fieldtrack) used).
The bench layer is not needed. Run it from a clean checkout: like the other benches it refuses uncommitted changes, so
the git SHA in the result identifies the code measured (`--allow-dirty true` for a trial run).

```sh
docker compose down -v
docker compose up --build -d postgres mosquitto api mcp
export FIELDTRACK_ADMIN_EMAIL=... FIELDTRACK_ADMIN_PASSWORD=...
sim() { dotnet run --project src/FieldTrack.Simulator -c Release -- "$@"; }
sim bench seed-history --fleet src/FieldTrack.Simulator/fleets/demo.json --compose-project fieldtrack
sim demo --fleet src/FieldTrack.Simulator/fleets/demo.json --scenario src/FieldTrack.Simulator/fleets/demo-scenario.json --rate 5 --duration 300
# demo stops publishing after 300 s; wait 2.5 more minutes so the Offline rule and Asset Status settle
# (bench ask refuses to start while a Reading was received in the last 150 s).
sim bench ask --compose-project fieldtrack
```

Each question in the versioned question file has a category, an answer kind (a number with a tolerance and
optional unit, an exact value or a set of names) and a SQL query for its ground truth, which the bench runs in a read-only transaction just before
asking. The SQL takes "now" from `@as_of`, the run's start (`asOf` in the result), never from the clock, so every
truth is taken at one instant and a recorded run can be graded again. The bench tells the agent the exact last line to
end with, `ANSWER: <value>`, and grades only that line: an answer without it is wrong and counted as a miss
(`finalLineMissing`; [ADR 0007](docs/adr/0007-ask-grader-reads-only-the-final-line.md) says why). A question stopped by the tool call cap or the time limit counts as wrong. Stopped questions have
no tool calls or token usage, so tool-call validity, tokens and $ per answer cover answered questions only (each says
how many); answer time covers every question. The result records the answerer and Ask's limits as `GET /ask/status`
reports them (`maxToolCalls`, `timeLimitSeconds`, and from #204 on `requestsPerMinute`), the model with what Ollama reports about it (version, quantization, sampling parameters such as
temperature, and the context length when the server reports it), the GPU and the question file's version and hash.
`--usd-per-million-prompt-tokens` and `--usd-per-million-completion-tokens` price a hosted model; a local one costs 0.
Ask allows 6 questions a minute per user by default (per address, or per IPv6 /64, for the Demo
Operator, whom every demo visitor shares); the bench waits out the limit when it hits it.

CI replays a recorded subset, `bench ask --replay bench/ask/replay.json`, with no model. Recording a new one
(`--record`) works on Docker Desktop only: the recorder listens on loopback, which a Linux engine's
`host.docker.internal` does not reach. The simulator prints the details when run with no arguments.

The bench also asks every question a second time with `tools: false` as a baseline: the same model and limits, told
to answer from its own knowledge. The gap between the two is what the tools add. The result has both scores, in
`results.agent` and `results.baseline`, and each answer in `results.answers[].agent` and `.baseline`.
`--baseline false` skips the baseline. With it, a run is 100 `POST /ask` calls and takes about an hour on qwen3:8b.
Start it well before 00:00 UTC: the truths for "yesterday" are taken at the run's start, so a run that crosses midnight
grades the later answers against the wrong day.

## License

MIT. See [LICENSE](LICENSE).
