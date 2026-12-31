# Results

The latest headline numbers, each linked to the JSON its run wrote. The methods and bars come from the benchmark method
([#17](https://github.com/Danie1Le/FieldTrack/issues/17)) and spec [#21](https://github.com/Danie1Le/FieldTrack/issues/21),
and the [README](../README.md#benchmarks) says how to run each one. Every `bench` JSON file also records the git SHA,
Docker limits, Postgres settings and image tags of its run. The two k6 summaries hold k6 metrics only, with no SHA or
environment, so the machine below and the commit named here are the only record of where the 2026-11-18 k6 run
happened. The commit of the earlier #126 run is not recorded.

All local runs below were taken on 2026-11-18 (UTC) from commit `8826c90`, each from an empty database, with no other
stack, test suite or benchmark running on the machine. The one cloud run is in [Azure demo](#azure-demo). The two Ask
FieldTrack runs came later, both on 2026-11-30: qwen3:8b from commit `933bb10` and gpt-5-mini from commit `6244abd`.
They have [their own section](#ask-fieldtrack).

## Machine

| | |
|---|---|
| Host | Windows 11 Home (10.0.26300), Intel Core i7-9700F (8 cores, 8 threads, 3.0 GHz), 16 GB RAM |
| Docker | Docker Desktop, engine 29.9.2, WSL 2 VM with 8 CPUs and 7.7 GB RAM |
| Disk | Docker's data was on a SATA SSD (ADATA SU650) for all the 2026-11-18 runs. It moved to a hard disk after the last of them, so the Ask FieldTrack runs came after the move |
| Stack | `docker-compose.yml` + `bench/docker-compose.bench.yml` (`shared_buffers=1GB`, `max_wal_size=4GB`, `track_commit_timestamp=on`, `$SYS` every second); PostgreSQL 16.15 + PostGIS 3.6, Mosquitto 2.1.2 |
| Load | The simulator ran on the host, publishing to the broker through Docker Desktop's port forwarding |

These are laptop numbers: one machine runs the publishers, the broker, ingest and Postgres.

## Headline numbers

| Metric | Bar | Result | | Run |
|---|---|---|---|---|
| Ingestion throughput, sustained | 2,000 msg/s for 10 min, ingest p95 < 200 ms, flat backlog | 1,999.9 msg/s achieved, 1,200,019 Readings, ingest p95 112 ms, backlog flat (max 1,937), 0 missing | **Pass** | [throughput](../bench/results/throughput-20261118T015803Z.json) |
| Ingest latency (commit time minus publish) | p95 < 200 ms | p50 42 ms, p95 112 ms, p99 243 ms, max 845 ms | **Pass** | same run |
| Data loss under failure | 0 missing, 0 duplicates | 10 SIGKILLs of the API container (ingest) in 10 min at 500 msg/s: 300,004 published, 300,004 stored, 0 missing, 0 duplicates; back up in 5.4-10.0 s | **Pass** | [crash](../bench/results/crash-20261118T020937Z.json) |
| Duplicate suppression | stored = N, key conflicts = N | N = 10,000 republished byte for byte: stored 10,000, key conflicts 10,000 | **Pass** | [duplicates](../bench/results/duplicates-20261118T022031Z.json) |
| Alert latency (publish to SignalR receive) | p95 < 500 ms | 200 of 200 Alerts: p50 69 ms, p95 97 ms, p99 226 ms (server p95 69 ms, push p95 29 ms) | **Pass** | [alert-latency](../bench/results/alert-latency-20261118T022626Z.json) |
| Offline detection accuracy | 100% detected within rule + 2 s, 0 false alarms | 10 of 10 long dropouts detected in time, 0 late, 0 missed, 0 false alarms (10 short dropouts ignored) | **Pass** | [offline](../bench/results/offline-20261118T022713Z.json) |
| Alert false positives (Hysteresis) | report counts and reduction; every Fault alerts in both | 55 false Alerts with Hysteresis 0, 47 with 8 °C: 14.5% fewer; 10 of 10 Fault windows alerted in both | **Pass** | [hysteresis](../bench/results/hysteresis-20261118T023256Z.json) |
| Geofence query time | < 50 ms with the GiST index | 1% square over 1,080,000 Readings: 33.5 ms warm median with the index (cold 117 ms), 500 ms without: 14.9x | **Pass** | [geofence](../bench/results/geofence-20261118T022342Z.json) |
| History query time | report % difference | One Asset's 24 h (180 Readings): partitioned 0.55 ms vs unpartitioned 0.45 ms warm median, partitioned 22% slower (cold 27 vs 13 ms) | Reported | [history](../bench/results/history-20261118T022454Z.json) |
| API load (k6, 50 Operators, 5 min) | p95 < 150 ms, < 0.1% failed | 24,613 requests, p95 13.7 ms, 0.000% failed; per endpoint p95: Asset list 6.9 ms, Active Alerts 4.4 ms, Alert history 7.3 ms, 24 h history 19.3 ms | **Pass** | [k6](../bench/results/k6-dashboard-2026-11-18T02-45-07-062Z.json) |
| Test coverage | 80%+ lines on the Domain | 97.4% (191 of 196 coverable lines) when the gate landed, enforced on every pull request | **Pass** | CI (`build-and-test` job) |
| Infra provisioning time | record it | Azure demo from empty: `terraform apply` 12 min 19 s for 31 resources, dashboard healthy 11 s later; destroy 23 min 42 s | Recorded | [Azure demo](#azure-demo) |
| Cloud cost per session | record it | Not measured: Cost Management had no data for the session yet | Open | [Azure demo](#azure-demo) |
| Ask FieldTrack accuracy (50 questions, local qwen3:8b) | report accuracy against SQL ground truth | Agent 27 of 50 correct (54.0%), the same model without tools 2 of 50 (4.0%); agent answer time p50 55.5 s, p95 120.0 s (the 120 s time limit; 8 of 50 stopped there); $0 per answer | Reported | [ask](../bench/results/ask-20261130T003747Z.json), [Ask FieldTrack](#ask-fieldtrack) |
| Ask FieldTrack accuracy (50 questions, gpt-5-mini on Azure OpenAI) | report accuracy against SQL ground truth | Agent 49 of 50 correct (98.0%), the same model without tools 1 of 50 (2.0%); agent answer time p50 10.4 s, p95 21.6 s (includes the network to Azure); cost per answer not known yet (the JSON's 0 is not the cost) | Reported | [ask](../bench/results/ask-20261130T082748Z.json), [gpt-5-mini run](#gpt-5-mini-on-azure-openai) |

The query benchmarks ran on data from `bench seed-history`
([seed run](../bench/results/seed-history-20261118T022125Z.json)): 200 Assets x 30 days x one Reading per 8 minutes along
the GPX routes, 31 daily partitions, seeded in 63 s.

## Notes and caveats

- **Sustained throughput passed here, and failed before.** The earlier 2,000 msg/s run on this laptop
  ([#44](https://github.com/Danie1Le/FieldTrack/issues/44)) failed: p50 ~97 ms but p95 6.2 s, multi-second
  `IO:WALSync` commit stalls and a backlog spiking to 24,000. That run shared the machine with other agents' test suites
  and stacks, and the simulator's pacing on Windows then fell 5% short of 2,000 msg/s (fixed in #105). On a quiet
  machine the same bar passes with margin. Treat it as a pass for this hardware with nothing else running; on a busy
  Docker Desktop the WAL flush is the first thing to give.
- **Ingest on Linux.** GitHub's Linux runners showed a different limit: a max-mode flood could drop ingest into ~200 ms
  read stalls because MQTTnet sets 8 KB socket buffers. Fixed in [#116](https://github.com/Danie1Le/FieldTrack/issues/116)
  (PR [#124](https://github.com/Danie1Le/FieldTrack/pull/124): 1 MiB on the ingest connection; 0 slow drains in 80 CI flood
  runs, against 13 before). No sustained 2,000 msg/s run on Linux is recorded.
- **Two latency clocks.** Ingest latency is the commit timestamp in Postgres (the Docker VM's clock, offset measured at
  ~1 ms) minus the Reading's Device time on the host. The same run's publish-to-PUBACK time (`tickToPubackMs`, p95 4 ms)
  is lower, although PUBACKs follow the commit, so the two clocks disagree by ~108 ms at p95 (112 ms against 4 ms). The page uses the
  stricter commit-timestamp number.
- **Crash duplicates.** The broker received 10 more PUBLISHes than were stored: publisher retries after a PUBACK
  timeout around a kill, dropped by the Reading key table as identical copies (`publisherRetryCopies`). The bench does
  not count broker redeliveries separately.
- **Geofence bar is shape-sensitive.** The bar applies to the headline square (5 positions). A 65-position circle of the
  same 1% took 52.4 ms warm with the index (8.8x faster than without): exact `ST_Covers` cost grows with vertices.
- **History difference is planning time.** At 180 rows both reads take under a millisecond; partition pruning costs
  more planning than it saves. A dense Asset (one Reading a second, ~86,000 rows in 24 h) is not measured.
- **Hysteresis reduction depends on the noise.** With noise sigma 2.5 °C around a 90 °C threshold, many false Alerts are
  separate excursions that no Hysteresis suppresses; Hysteresis mainly removes the flapping inside Fault windows (40 Alerts
  in 10 windows without it, 10 with it). Parameters were not tuned to flatter the result.
- **k6 ran on a young history.** The stack was fresh and the simulator (`--rate 20`, demo fleet) had published for one minute before the 5-minute test, so each Asset held at most ~1,500 Readings and the 24 h history call never had to thin. The heavy case, a full 24 h at demo rate thinned to 1,500 points, was measured when that path was built ([#126](https://github.com/Danie1Le/FieldTrack/issues/126)): p95 34 ms overall, 24 h history p95 52 ms, 0% failed ([run](../bench/results/k6-dashboard-2026-11-17T23-12-51-953Z.json)). Before #126 the history read returned every Reading and the test failed at p95 1,006 ms (#47).
- **Replay is thinned to 1,500 points.** The Asset detail replay draws at most 1,500 points per range: a 24 h route keeps
  a vertex about every 600 m, and a range of 1,500 Readings or fewer shows every Reading. At 3,000 points the readings p95
  sat on the 150 ms bar, so the cap was halved; a 24 h route is coarser as a result.
- **Coverage** is from CI, not a bench run: the Domain was at 97.4% when the gate landed (#49); CI fails a pull request below 80%.

## Ask FieldTrack

One `bench ask` run, started at 00:37:47 UTC on 2026-11-30 from commit `933bb10`, on a fresh stack. No other
project's containers, builds or test runs were on the machine: `docker ps`, checked every minute, showed only the
stack's four containers and Docker's idle `buildx_buildkit_default`. Each of the 50 questions (question file version 7) went through
`POST /ask` twice: once with the MCP tools, then once with `tools: false` as the baseline. Raw result:
[ask-20261130T003747Z.json](../bench/results/ask-20261130T003747Z.json). Times are rounded to 0.1 s and token counts
to whole tokens here; the JSON has the exact values. The grader reads only the final `ANSWER:` line of an answer, so an
answer without it counts as wrong ([ADR 0007](adr/0007-ask-grader-reads-only-the-final-line.md) gives the reason).

| | Agent (with tools) | Baseline (no tools) |
|---|---|---|
| Correct | 27 of 50 (54.0%) | 2 of 50 (4.0%) |
| Answered without the final `ANSWER:` line (graded wrong) | 9 | 1 |
| Stopped at the 120 s time limit (graded wrong) | 8 | 0 |
| Valid tool calls | 77 of 86 (89.5%), over the 42 questions it answered | none made |
| Answer time p50 / p95 | 55.5 s / 120.0 s (p95 is the 120 s time limit; 8 of 50 stopped there) | 7.6 s / 42.9 s |
| Tokens per answer, prompt / completion | 6,878 / 1,592 (the 42 answers with usage) | 171 / 763 (all 50) |
| Cost per answer | $0 (local model) | $0 |

Answer time covers all 50 questions. Tool calls and tokens cover only the 42 the agent answered, because a stopped
question carries no trace and no usage, so they leave out the 8 stopped questions.

| Category | Questions | Agent | Baseline |
|---|---|---|---|
| counts | 5 | 5 | 0 |
| lists | 2 | 2 | 0 |
| alerts | 4 | 2 | 0 |
| extremes | 7 | 0 | 0 |
| follow-ups | 5 | 1 | 0 |
| time-ranges | 4 | 1 | 0 |
| geofences | 5 | 3 | 0 |
| offline | 5 | 3 | 0 |
| rules | 5 | 5 | 2 |
| asset-groups | 5 | 3 | 0 |
| latest | 3 | 2 | 0 |

| Setup | |
|---|---|
| Model | qwen3:8b, Q4_K_M, served by Ollama 0.6.8 as `qwen3:8b-ctx6144`, built from [`bench/ask/Modelfile`](../bench/ask/Modelfile) |
| Context | `num_ctx` 6144 (see below) |
| Sampling | Ask sends no sampling options, so the model's defaults apply: temperature 0.6, top_k 20, top_p 0.95, repeat_penalty 1 |
| Ask limits | 10 tool calls and 120 s per question (`parameters.answerer.settings`) |
| Machine | The laptop under [Machine](#machine): Windows 11 Home, Intel Core i7-9700F, 16 GB RAM, NVIDIA GeForce RTX 2070 Super 8 GB (driver 610.88), Docker engine 29.9.2 (VM with 8 CPUs and 7.7 GB). The RAM, GPU, driver and Docker engine and VM are from the JSON. The Windows edition and CPU model are from [Machine](#machine), not the JSON, which records only Windows 10.0.26300 and the CPU family. Docker Desktop was 4.98.0 (read from the installed app, not in the JSON). `ollama ps`, read by hand during the run, showed the model 100% on the GPU |
| Data | `bench seed-history` on the demo fleet, then the demo Scenario for 300 s. Unchanged over the run: 28,351 Readings and Alerts Open 3, Resolved 2 |

The commands, from the repo root. `sim` is the Release build of the simulator
(`dotnet src/FieldTrack.Simulator/bin/Release/net10.0/FieldTrack.Simulator.dll`). The stack ran as compose project
`ft189` with its ports moved by an override file, which is why the addresses differ from the README. `.env` had demo
mode on, `FIELDTRACK_ASK_ENDPOINT=http://host.docker.internal:11434/v1` and `FIELDTRACK_ASK_MODEL=qwen3:8b-ctx6144`.

```sh
ollama create qwen3:8b-ctx6144 -f bench/ask/Modelfile
docker compose -p ft189 up --build -d postgres mosquitto api mcp
db="Host=localhost;Port=25489;Database=fieldtrack;Username=fieldtrack"
sim bench seed-history --fleet src/FieldTrack.Simulator/fleets/demo.json --compose-project ft189 --api http://127.0.0.1:28189 --db "$db"
sim demo --fleet src/FieldTrack.Simulator/fleets/demo.json --scenario src/FieldTrack.Simulator/fleets/demo-scenario.json \
  --rate 5 --duration 300 --api http://127.0.0.1:28189 --mqtt-port 21889
# 170 s after the demo stopped:
sim bench ask --compose-project ft189 --api http://127.0.0.1:28189 --db "$db" --out <scratch folder>
```

The JSON was copied from the scratch folder unchanged.

### Why the context is 6144 tokens

Apart from the last paragraph, the figures in this section are not in the JSON. They come from Ollama's server log
and from checks by hand, each named where it appears.

Ollama 0.6.8 gives a model 4096 tokens of context unless the model sets its own, and its OpenAI-compatible API, which
Ask uses, ignores a `num_ctx` sent with the request. Prompts that hold a `get_readings` result reach about 8,200 tokens
(the log's truncation warnings), and Ollama then drops the start of the prompt, question included. The Modelfile sets a
larger window in the model itself.

On this 8 GB card the Windows desktop held about 0.9 GB with no model loaded (`nvidia-smi`, read by hand), and
Ollama's server log reported about 6.8 GiB available. The same log estimates 7.0 GiB for 8192 tokens, which puts one
layer on the CPU; a hand test with the eval counters of Ollama's `/api/generate` showed generation dropping from about
56 to 24 tokens a second. The log estimates all 6.8 GiB for 7168 tokens, and a run at 7168 lost its runner to a CUDA
out-of-memory error at question 33. For 6144 it estimates 6.5 GiB, and `ollama ps` showed the model fully on the GPU.

The JSON records the window in
`results.model.ollama.parameters` (`num_ctx 6144`). `contextLength` is null because Ollama 0.6.8 does not report it.

### Limits of this result

- Long prompts were still cut. Ollama's server log shows 9 prompts truncated to 6144 tokens during the run: eight of
  8,216 to 8,243 tokens and one of 14,785. The count comes from the log; the JSON does not have it, and the log does
  not say which questions the prompts belonged to. The agent scored 0 of 7 on the extremes and 1 of 4 on the time
  ranges, the questions that read Readings with `get_readings`. That the truncation explains part of those scores is
  an inference: the time limit or the model's arithmetic could account for them too.
- 8 of the agent's 50 questions hit the 120 s time limit and count as wrong: `engine-temp-alert-assets`,
  `hottest-truck-yesterday-morning`, `generator-average-fuel-yesterday`, `outside-geofence`, `generator-offline-alerts`,
  `offline-alert-assets`, `haul-fleet-active-alerts` and `power-site-active-alerts`. They put the agent's p95 answer
  time at the limit.
- Two questions can pass by accident. Seeded fuel is uniform random per Reading, so an agent that averages the wrong
  window still lands within the tolerance about 8% of the time on each of `generator-average-fuel-yesterday` and
  `truck-1-average-fuel-yesterday`. Neither inflated this run: the agent got both wrong.
- Three questions can be guessed without tools: North yard's kind (`yard-kind`, Inclusion), the low-fuel threshold
  (`low-fuel-threshold`, 10 %) and the Offline rule's delay (`generator-offline-seconds`, 60 s). The agent got all three
  right. The baseline got `low-fuel-threshold` right and the other two wrong. Its other correct answer is
  `disabled-rules`, whose truth is "none".
- qwen3:8b samples at temperature 0.6, so a second run would answer differently, and this run was not repeated. It
  measured no other machine and no hosted model; the gpt-5-mini run below is a separate run.
- Three attempts on 2026-11-29 are not used. The 7168-token run lost its runner at question 33. A 6144-token run
  started while desktop apps held more VRAM, got a layer on the CPU and failed at question 6. A complete 6144-token run
  had another project's builds running beside it.

### gpt-5-mini on Azure OpenAI

The same `bench ask` with the same 50 questions (version 7), run once against gpt-5-mini instead of qwen3:8b. Raw
result: [ask-20261130T082748Z.json](../bench/results/ask-20261130T082748Z.json). Times are rounded to 0.1 s and token
counts to whole tokens here; the JSON has the exact values. Unlike the qwen3:8b run, all 50 agent answers carried a
trace and usage, so every figure below covers all 50.

From the JSON: the run started at 08:27:48 UTC on 2026-11-30 (`startedAt`), from commit `6244abd` with a clean tree
(`gitSha`, `gitDirty`), on frozen data (`data.frozen`): 28,351 Readings and Alerts Open 3, Resolved 2, before and after.

Not in the JSON, with where each fact comes from:

- The run ended at 08:54:45 UTC, and began at 08:27:45 UTC, three seconds before `startedAt`: both times are from the log
  of the script that wrapped the run.
- No other containers ran during the run: a `docker ps` log taken every minute, as for the qwen3:8b run. The JSON's
  `containers` list is only the four services of this compose project.
- The seed was fresh: the seed script ran just before the demo Scenario and the bench.
- The model's version, the GlobalStandard SKU and the region (eastus2) are from the Azure deployment as created with
  the `az` CLI. The JSON has only the model name.

| | Agent (with tools) | Baseline (no tools) |
|---|---|---|
| Correct | 49 of 50 (98.0%) | 1 of 50 (2.0%) |
| Answered without the final `ANSWER:` line (graded wrong) | 0 | 0 |
| Stopped at the 120 s time limit (graded wrong) | 0 | 0 |
| Valid tool calls | 97 of 97 (100%) | none made |
| Answer time p50 / p95 | 10.4 s / 21.6 s | 6.0 s / 11.1 s |
| Tokens per answer, prompt / completion | 6,128 / 1,137 | 160 / 787 |
| Cost per answer | not known yet, see the limits | not known yet |

The agent's one miss is `backlog-alert-assets` (alerts). The baseline's one correct answer is `disabled-rules`, whose
truth is "none".

| Category | Questions | Agent | Baseline |
|---|---|---|---|
| counts | 5 | 5 | 0 |
| lists | 2 | 2 | 0 |
| alerts | 4 | 3 | 0 |
| extremes | 7 | 7 | 0 |
| follow-ups | 5 | 5 | 0 |
| time-ranges | 4 | 4 | 0 |
| geofences | 5 | 5 | 0 |
| offline | 5 | 5 | 0 |
| rules | 5 | 5 | 1 |
| asset-groups | 5 | 5 | 0 |
| latest | 3 | 3 | 0 |

| Setup | |
|---|---|
| Model | gpt-5-mini (`results.model.name` is `gpt-5-mini-2025-08-07`). Azure OpenAI, GlobalStandard SKU, eastus2: from the Azure deployment, not the JSON |
| Sampling | Ask sends no sampling options, so the service defaults apply |
| Ask limits | 10 tool calls and 120 s per question (`parameters.answerer.settings`) |
| Machine | The laptop under [Machine](#machine), as for the qwen3:8b run, running the API, MCP server, Postgres and Mosquitto. The model ran in Azure, so the GPU the JSON lists was not used |
| Data | `bench seed-history` on the demo fleet, then the demo Scenario for 300 s, as for the qwen3:8b run |

The commands are those of the qwen3:8b run, except that `.env` pointed `FIELDTRACK_ASK_ENDPOINT` and
`FIELDTRACK_ASK_MODEL` at the Azure OpenAI deployment and its key, and the last command passed both price flags as 0:

```sh
sim bench ask --compose-project ft189 --api http://127.0.0.1:28189 --db "$db" --out <scratch folder> \
  --usd-per-million-prompt-tokens 0 --usd-per-million-completion-tokens 0
```

The JSON was copied from the scratch folder unchanged.

#### Limits of the gpt-5-mini result

- One run. It was not repeated, so the 49 of 50 carries run-to-run noise that this run cannot measure. No other model,
  region or machine was measured.
- The cost is not known yet. The JSON's `usdPerAnswer` fields are 0 only because the prices were passed as 0; 0 is not
  the cost. Azure's public retail prices API lists only priority-processing meters for gpt-5-mini, not a standard
  rate, so no price was available to pass (the lookup is not in the JSON, and the API's answer
  can change). The real cost will come from Azure Cost Management in a follow-up. The token
  counts above are measured; no dollar figure is estimated from them here.
- Answer time includes the network round trip from the laptop to Azure, which the local qwen3:8b times do not have, so
  the times are not a measure of the model alone.
- GlobalStandard deployments may process a request in any Azure region, so the model did not necessarily run in
  eastus2.
- Not a model-only comparison with qwen3:8b. That run held the model to a 6,144-token context window and 9 of its
  prompts were truncated (see its limits above); gpt-5-mini had no such limit. The 49 of 50 against 27 of 50, and the 0
  stopped and 0 missing `ANSWER:` lines against 8 and 9, therefore mix three things: the model, the context window, and
  a local 8B model on an 8 GB card against a hosted one with a network round trip.
- The two runs are from different commits: qwen3:8b ran at `933bb10`, gpt-5-mini at `6244abd`. Between them only
  `README.md`, `docs/RESULTS.md` and the qwen3:8b result JSON changed (`git diff --stat 933bb10 6244abd`): no code and
  no change to the Modelfile. The question file is the same (version 7).

## Azure demo

One session on 2026-11-19 (UTC): the demo stack was deployed from empty, from `main` at `3b646be`, into northcentralus.
It ran the demo Scenario, was measured for about 11 minutes, and was destroyed. How to run it again, what it cost and
the problems we hit are in [DEPLOY-AZURE.md](DEPLOY-AZURE.md). Every measurement ran from the laptop above over a
residential internet connection.

| Measured | Result | Status | Run |
|---|---|---|---|
| Alert latency (publish over `wss` to SignalR receive, through ingress and nginx) | 200 of 200 Alerts, 0 missed: p50 121.0 ms, p95 164.9 ms, p99 187.7 ms (server p95 117.6 ms, push p95 52.8 ms). The local run gives p95 97 ms | **Pass** (p95 < 500 ms) | [alert-latency](../bench/results/alert-latency-20261119T041936Z.json) |
| Provisioning time | Apply demo workflow 13 min 01 s; `terraform apply` 12 min 19 s for 31 resources; dashboard and `/api/health` healthy 11 s after the apply | Recorded | Apply demo job summary |
| Destroy time | Destroy demo's destroy step 23 min 42 s. The bootstrap stack (14 resources) applied in 101 s and destroyed in 39 s | Recorded | Workflow summaries |
| MQTT over `wss` through Container Apps ingress | The bench's 410 Readings (10 Devices x 41) went from the laptop over `wss` and were all stored, and every breach raised an Alert. The simulator Container App's Readings arrived too: about 3,011 in the API's first 13 minutes, roughly one per second per Asset | Verified | Same alert-latency run |
| Per-visitor sign-in rate limit behind ingress and nginx | From the laptop, sign-ins 1 to 10 got 401 and 11 to 12 got 429. In the same minute, a request from the Container Apps environment's own outbound address was not rate limited, so each visitor gets their own partition. The default trusted proxy networks needed no change | Verified | [Steps](DEPLOY-AZURE.md#5-measure) |
| 31-day CSV export through nginx and ingress | 15 of 15 exports returned 200 with the full file. The largest was 633 rows (78,299 bytes), downloaded in 399 ms | Works at small size | [csv-export](../bench/results/csv-export-20261119T042511Z.json) |

At p95 the cloud run is 68 ms slower than the local one. Push (Alert created to SignalR receive) went from 29 ms to
53 ms at p95, and the server part (publish to Alert created) from 69 ms to 118 ms. The server part includes the
publish's trip from the laptop to Azure.

**The alert-latency JSON says `gitDirty: true`.** The bench could not reach a deployed stack until
[#179](https://github.com/Danie1Le/FieldTrack/pull/179), which merged after the session. The run was made from a clone
of `3b646be` with a local patch that did what #179 later added: publish over `wss` as broker user `simulator`, prefix
the API and hub paths with `/api`, and take the clock offset by hand (14 ms; the laptop measured 13.2 to 15.0 ms behind
NTP just before). The file is kept byte for byte. It still carries the laptop's Docker Desktop description, which the run
did not use, and empty `containers` and `postgres`. The total latency uses the laptop's clock alone, so it is exact. The
server and push split assumes the Azure hosts keep NTP time, so it is approximate. With #179 merged, the command in
[DEPLOY-AZURE.md](DEPLOY-AZURE.md#5-measure) runs the same bench from `main`.

The CSV export file is not a `bench` run. A one-off script signed in as the Admin, exported each Asset for the last 31
days, and timed the export ticket, the first byte and the download. It records no environment.

### Not measured

- **The PostGIS version on Azure.** The server accepts connections only from Azure addresses, and the session did not
  read the database password, so no SQL ran. The server reports PostgreSQL 16 with `azure.extensions = POSTGIS`. The
  API migrates the database before it listens, and it started with the database healthy; the Scenario's Geofence Alert
  was raised in the cloud. So the migrations ran and PostGIS works, but the extension's version is unknown.
- **A real 31-day CSV export against the 240 s ingress timeout.** The stack was 13 minutes old. The exports above show
  that the streamed download works through both proxies, and say nothing about the timeout. A real 31-day export at demo
  rate is about 2.7 million Readings per Asset.
- **Whether the Reading key index stays cached on B1ms** (ADR 0004) at demo volume, for the same reason.
- **Cost per session.** Cost Management returned no rows for the session when checked, and its data lags 8 to 24 hours.
  At Azure list prices the stack costs about $0.15 an hour before the Container Apps free grant
  ([estimate](DEPLOY-AZURE.md#what-it-cost)). The free account was never upgraded, so the credit covered whatever it
  cost.
