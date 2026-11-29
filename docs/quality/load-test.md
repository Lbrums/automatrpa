# Load test (RNF-014)

Status: M8, provisional DEC-151. RNF-014 sets these targets, with the values of DEC-70:

- 200 published flows per environment;
- 20 runs at once, with no degradation;
- p95 latencies:
  - dispatch with a free slot under 2 s;
  - a schedule fires within 5 s of its time;
  - events arrive within 5 s;
  - API reads take under 500 ms;
- the core's memory stays stable for 24 hours.

The targets hold on the reference server, 16 vCPU and 32 GB (DEC-64). The test strategy runs them at CI scale
and, before 1.0, on that server (DEC-67).

## 1. The CI-scale test

`tests/AutomatRpa.Integration.Tests/LoadTests.cs`,
`RNF_014_200_flows_and_200_triggers_in_a_minute_run_20_at_once_within_the_latency_targets`, sets up:

- the core of the product, in the test's process, with the public API and the agent channel over TLS;
- 200 published flows, each with one step that works for 1.5 s;
- one agent of 20 slots, in process. Each attempt is a real Python step process;
- the run limit at 20 (`RunLimit`, `--run-limit` of DEC-151), the reference server's default.

It triggers runs through `POST /runs` with an idempotency key, as an operator with a token:

1. 20 runs one at a time, 250 ms apart. Their dispatch latency, from the trigger to the dispatch of the
   attempt, is the "dispatch with a free slot".
2. 200 runs from 8 concurrent clients. Meanwhile, a reader calls `GET /runs?limit=50` every 200 ms and
   counts the attempts in flight.

It fails unless every one of these holds:

- the 200 triggers take under a minute;
- every trigger gives a distinct run, and all 220 runs succeed;
- each step ran exactly once (one execution file per run, no step run with a second try);
- exactly 20 attempts ran at once at the peak, never more;
- the dispatch with a free slot has a p95 of 2 s or less;
- `GET /runs` has a p95 of 500 ms or less.

The test runs only with `ARP_LOAD_TESTS=required`. The manual workflow `.github/workflows/load.yml` sets
it, on Linux and Windows Server 2022, and writes the measurements to the job summary. One client triggers
200 runs in a minute, more than the 120 requests a minute per identity of DEC-147, so the test turns that
limit off. An integrator that triggers this many runs needs the limit raised
(`--api-requests-per-minute`) or several service accounts.

## 2. Measurements

| Where | Date | 200 triggers | All ended | Most at once | Dispatch, free slot, p95 | `GET /runs` p95 |
| --- | --- | --- | --- | --- | --- | --- |
| Linux sandbox, 4 vCPU (Ubuntu 24.04) | 29/11/2026 | 2.4 s | 20.8 s | 20 | 242 ms | 66 ms (97 reads) |
| GitHub runner, Linux | pending | | | | | |
| GitHub runner, Windows Server 2022 | pending | | | | | |

The work alone takes 200 × 1.5 s / 20 slots = 15 s, so the 20.8 s to drain includes about 6 s of
overhead: process starts and the dispatch passes.

## 3. Not covered here

- **Schedule firing and event latency.** The schedule tests (CA-007) and the interface test of CA-015.1
  (a state change shown within 5 s) check them, but not under this load.
- **The 24-hour soak** for the core's memory. A GitHub runner stops a job after 6 hours.
- **The reference server.** RNF-014 passes in the M8 exit only on a 16 vCPU and 32 GB server, with the
  mixed load of PoC-01 (about 40% duty cycle). The maintainers provide the server. The test above runs
  there unchanged: `ARP_LOAD_TESTS=required dotnet test --project tests/AutomatRpa.Integration.Tests -c
  Release --filter-method "*RNF_014_*"`. During the 24 hours, watch the core's private bytes with
  Performance Monitor, or with the metrics of `GET /metrics`.
