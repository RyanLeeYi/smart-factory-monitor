<div align="center">

# smart-factory-monitor

**Equipment monitoring and fault detection (FDC) for a simulated semiconductor fab**

[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![SQL Server](https://img.shields.io/badge/SQL%20Server-2022-CC2927?logo=microsoftsqlserver&logoColor=white)](https://www.microsoft.com/sql-server)
[![MQTT](https://img.shields.io/badge/MQTT-Mosquitto-660066?logo=eclipsemosquitto&logoColor=white)](https://mosquitto.org/)
[![Kubernetes](https://img.shields.io/badge/Kubernetes-k3d-326CE5?logo=kubernetes&logoColor=white)](https://k3d.io/)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

[Overview](#overview) • [Getting started](#getting-started) • [How it works](#how-it-works) • [FDC evaluation](#fdc-evaluation) • [Reliability](#reliability) • [Development](#development)

[繁體中文](README.zh-TW.md)

![Grafana dashboard: OEE per tool, SEMI E10 states, OEE trend, sensor traces, alerts and lot yield](docs/dashboard.png)

</div>

## Overview

Six simulated tools (Etch, CVD, Litho) stream sensor readings over MQTT once per second. The system stores them in SQL Server, computes OEE every minute, detects and classifies four kinds of faults, sends alerts to LINE, and shows everything on a Grafana dashboard.

It is a portfolio project: an end-to-end, testable version of what a fab's equipment-monitoring stack does, with numbers measured rather than claimed.

- **SEMI E10 states and OEE.** Productive, Standby, Unscheduled Down and the rest, rolled up into availability, performance and quality every minute.
- **Fault detection and classification.** Four faults, rule- and statistics-based, scored against injected ground truth: 93–100% recall and 95.8–100% precision per class.
- **At-least-once ingestion.** ACK after commit plus an idempotent unique index: 1,000 messages/s for 10 minutes with zero loss and zero duplicates.
- **Alerts that behave.** Sent within milliseconds of detection, at most one per tool and fault every 10 minutes, with a recovery notice when the fault clears.
- **One command to run.** Docker Compose for a laptop, kustomize manifests for Kubernetes.

## Getting started

### Prerequisites

- [Docker Desktop](https://www.docker.com/products/docker-desktop/)
- [PowerShell 7](https://learn.microsoft.com/powershell/scripting/install/installing-powershell)
- [.NET 10 SDK](https://dotnet.microsoft.com/download) (only to run tests or the evaluation)

### Run with Docker Compose

```powershell
git clone https://github.com/RyanLeeYi/smart-factory-monitor.git
cd smart-factory-monitor
.\init.ps1
```

On first run `init.ps1` creates `.env` with random passwords, then builds and starts SQL Server, Mosquitto, the three services and Grafana.

Open the dashboard at http://localhost:3300 (anonymous view). OEE appears after the first full minute.

> [!NOTE]
> Grafana defaults to port 3300 because port 3000 often falls inside a Windows Hyper-V reserved range. Change `GRAFANA_PORT` in `.env` if you need another port.

### Inject a fault

The simulator injects random faults on its own. To trigger one yourself:

```powershell
Invoke-RestMethod -Method Post http://localhost:5080/faults -ContentType application/json `
  -Body '{"machineId":"ETCH-01","type":"VibrationSpike","durationSeconds":60}'
```

| Field | Values |
|---|---|
| `machineId` | `ETCH-01`, `ETCH-02`, `CVD-01`, `CVD-02`, `LITHO-01`, `LITHO-02` (`GET /machines`) |
| `type` | `TemperatureDrift`, `VibrationSpike`, `PressureDrop`, `SensorStuck` |
| `durationSeconds` | 1–3600, default 120 |
| `severity` | (0, 1], default 1. Mild faults are harder to detect |

`GET /faults` lists active faults. The alert shows up in the dashboard's alert table within a second.

### LINE alerts

Set `LINE_CHANNEL_ACCESS_TOKEN` and `LINE_TO` (user, group or room id) in `.env`, then `docker compose up -d analyzer`. Without them, alerts are logged and stored only.

### Run on Kubernetes (k3d)

```powershell
winget install k3d.k3d Kubernetes.kubectl
.\scripts\k3d-up.ps1
```

The script creates a local cluster, builds and imports the images, creates a Secret from `.env`, and applies `deploy/` with kustomize. Grafana is on http://localhost:3301.

> [!NOTE]
> The Compose path is verified end to end. The k3d manifests are validated with `kubectl kustomize` but have not yet been run on a cluster.

## How it works

```mermaid
flowchart LR
    SIM["Simulator<br/>6 tools, 1 Hz<br/>POST /faults"] -- "MQTT QoS 1" --> BROKER[(Mosquitto)]
    BROKER -- "shared subscription<br/>persistent session" --> ING["Ingest<br/>ACK after commit"]
    BROKER -- "direct subscription" --> ANA["Analyzer<br/>FDC, alerts,<br/>OEE per minute"]
    ING -- "SqlBulkCopy" --> DB[(SQL Server)]
    ANA --> DB
    ANA -- "push" --> LINE[LINE]
    ANA -- "latest state, 1/s" --> REDIS[(Redis)]
    DB --> GRAF[Grafana]
    REDIS -- "current-state panel" --> GRAF
```

| Project | Responsibility |
|---|---|
| `SmartFactory.Simulator` | Tools with SEMI E10 states, 25-wafer lots, yield 98% (80% while faulted), process transients, fault injection API |
| `SmartFactory.Ingest` | MQTT to SQL Server, at-least-once with idempotent writes |
| `SmartFactory.Analyzer` | FDC, alert cooldown and recovery, per-minute OEE, raw-data retention (`Retention:RawDays`, default 7) |
| `SmartFactory.Eval` | Offline FDC scoring against injected faults |
| `SmartFactory.Shared` | Message contracts, tool specs, MQTT connection, database schema |

### OEE

OEE = Availability x Performance x Quality, computed per tool per minute:

- **Availability**: productive time / planned time. Planned time excludes Non-Scheduled and Scheduled Down, as defined by SEMI E10.
- **Performance**: wafers x ideal cycle time / productive time, capped at 100%.
- **Quality**: good wafers / all wafers.

### Process context and step summaries

Every telemetry row carries `RecipeId`, `Step` and `WaferNo` (e.g. Etch runs Stabilize, MainEtch, OverEtch, Purge on each wafer). Fab FDC and SPC compare like with like: the same step of the same recipe, not a raw time series across a whole run.

When a wafer finishes, the Analyzer writes one row per step and sensor to `StepSummary`: count, mean, standard deviation, min, max and slope. These summary indicators are what SPC charts track per wafer, and the input a multivariate method (PCA, T²) would need. They are kept forever; raw telemetry is purged after `Retention:RawDays`.

### Faults

| Fault | Real-world cause | Signature | Rule |
|---|---|---|---|
| Temperature drift | Heater ageing | Slow ramp | Mean of last 10 > nominal + 2.5σ |
| Vibration spike | Loose part | Spikes | One sample > nominal + 6σ |
| Pressure drop | Chamber leak | Steady decline | Mean of last 5 < nominal − 3σ |
| Sensor stuck | Sensor failure | Flat line | 10 identical readings |

A fault starts on the first hit and clears after 10 consecutive clean samples, so alerts do not flap.

## FDC evaluation

The simulator records every fault it injects, so detection can be scored. Random faults have random severity, and the signal includes normal process transients: heater overshoot when a lot starts and a vibration bump on each wafer transfer.

```powershell
dotnet run --project src/SmartFactory.Eval   # 6 tools, 24 simulated hours, seed 42
```

| Fault | Injected | Naive rules<br/>recall / precision | Context-aware rules<br/>recall / precision | Mean latency (s) |
|---|---:|---:|---:|---:|
| Temperature drift | 164 | 100% / **20.2%** | 100% / 95.8% | 43.1 |
| Vibration spike | 158 | 100% / 87.3% | **93.0%** / 100% | 10.3 |
| Pressure drop | 162 | 100% / 100% | 100% / 100% | 16.3 |
| Sensor stuck | 181 | 100% / 100% | 100% / 100% | 8.0 |

The naive temperature rule fired on almost every lot start. The context-aware version ignores drift for 30 seconds after a lot starts and allows an extra 3σ of vibration on transfer seconds. Precision recovers; the cost is missing the mildest vibration faults and a few seconds of latency. Latency is for the context-aware rules.

> [!TIP]
> A unit test fails the build if any class drops below 0.9 recall or 0.8 precision, so rule changes are measured rather than eyeballed.

## Reliability

| Mechanism | What it guarantees |
|---|---|
| QoS 1, manual ACK after the batch commits | A crash before the commit means the broker redelivers |
| Unique index on `MessageId` with `IGNORE_DUP_KEY = ON` | Redeliveries are dropped by SQL Server inside the same bulk insert |
| Persistent session (`CleanStart=false`, fixed client id) | The broker queues messages while ingest is down |
| Shared subscription `$share/ingest/...` | Each message goes to one ingest replica |
| Ingest as a StatefulSet on Kubernetes | A restarted pod keeps its client id, and so its queued session |
| Analyzer subscribes to MQTT directly | Alerts fire in milliseconds; it replays the last 5 minutes from the database on start |

Verified with real infrastructure:

- **Restart test** (Testcontainers): publish 100, stop ingest, publish 100 new and 50 duplicates, restart. Exactly 201 rows, including one probe message.
- **Latency test** (Testcontainers): inject a vibration spike on a running tool. An alert row appears in under 5 seconds; about 0.2 s measured on Compose.
- **Load test** (Compose, one ingest replica): 1,000 tools for 10 minutes at about 1,000 messages/s. 606,000 telemetry rows and 1,633 lot rows stored, matching every published message, with zero duplicates.

To repeat the load test, set `MACHINE_COUNT=1000` in `.env`, run `docker compose up -d simulator`, and compare `GET http://localhost:5080/stats` with the row count in `dbo.Telemetry`.

- **Dashboard queries** (`scripts/bench-dashboard.sql`, 20 runs each, average / p95): at 6 tools every panel is under 10 ms. After 30 minutes at 1,000 tools (2.5 M telemetry rows), the slowest panel is 101 / 126 ms, and one 5-second refresh costs about 0.4 s of database time. SQL alone is fast enough at this scale.
- **Redis live state** (Grafana `/api/ds/query`, 20 runs, average / p95, 1,000 tools): the current-state panel takes 81 / 104 ms from Redis versus 156 / 245 ms from SQL (75 / 109 ms of that is the SQL itself). The speed-up is not why Redis is there: the point is that the panel everyone keeps open no longer queries the database that ingest is writing 1,000 rows a second into. The Analyzer writes each tool's latest values once a second; if Redis is down, FDC, alerts and OEE keep running and only that panel goes stale.

## Development

```powershell
dotnet build
dotnet test --filter "Category!=Integration"   # 35 unit tests
dotnet test --filter "Category=Integration"    # 2 integration tests, needs Docker
python scripts/gen-dashboard.py                # regenerate the Grafana dashboard JSON
```

```
src/
  SmartFactory.Shared/       contracts, tool specs, MQTT, schema
  SmartFactory.Simulator/    tools + fault injection API
  SmartFactory.Ingest/       MQTT -> SQL Server
  SmartFactory.Analyzer/     FDC, alerts, OEE, retention
  SmartFactory.Eval/         FDC evaluation
tests/SmartFactory.Tests/    xUnit + Testcontainers
deploy/                      Mosquitto, Grafana provisioning, k8s manifests (shared by Compose and kustomize)
```

> [!WARNING]
> Grafana reads SQL Server as `sa`, and the analyzer runs as a single replica because FDC windows and cooldowns live in memory. Both are fine for a local demo; add a read-only login and partition by tool before going further. Sensors are simulated, with no PLC, OPC UA or SECS/GEM integration.
