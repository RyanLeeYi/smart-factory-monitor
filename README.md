# smart-factory-monitor — Equipment Monitoring & FDC for a Simulated Fab

[繁體中文](README.zh-TW.md)

Six simulated semiconductor tools stream sensor data over MQTT. The system stores it in SQL Server, computes OEE every minute, detects and classifies four kinds of faults (FDC), alerts on LINE, and shows it all on a Grafana dashboard. One command starts it with Docker Compose; another runs it on a local Kubernetes cluster (k3d).

> Portfolio project. The goal is an end-to-end, testable version of what a fab's equipment-monitoring stack does: reliable ingestion, SEMI E10 states, OEE, fault detection with measured precision/recall, and horizontal scaling on Kubernetes.

![demo](docs/demo.gif)

## Architecture

```mermaid
flowchart LR
    SIM["Simulator<br/>6 tools, 1 Hz<br/>POST /faults"] -- "MQTT QoS 1<br/>factory/{id}/telemetry" --> BROKER[(Mosquitto)]
    BROKER -- "$share/ingest/...<br/>persistent session" --> ING["Ingest x3<br/>ACK after commit"]
    BROKER -- "direct subscribe" --> ANA["Analyzer<br/>FDC + alerts<br/>OEE per minute"]
    ING -- "SqlBulkCopy" --> DB[(SQL Server)]
    ANA -- "Alerts, OeeMinute" --> DB
    ANA -- "push" --> LINE[LINE]
    DB --> GRAF[Grafana]
```

| Service | Responsibility |
|---|---|
| `SmartFactory.Simulator` | Etch / CVD / Litho tools with SEMI E10 states, 25-wafer lots, yield 98% (80% while faulted), fault injection API, random-fault mode |
| `SmartFactory.Ingest` | MQTT to SQL Server with at-least-once delivery and idempotent writes |
| `SmartFactory.Analyzer` | FDC (detect + classify), alert cooldown and recovery notices, per-minute OEE, raw-data retention |
| `SmartFactory.Eval` | Offline FDC evaluation against injected ground truth |

## Domain in one paragraph each

- **SEMI E10** splits equipment time into Productive, Standby, Engineering, Scheduled Down, Unscheduled Down and Non-Scheduled. Planned time excludes the last two, which is what OEE availability is measured against.
- **OEE** = Availability x Performance x Quality. Availability = productive / planned time; Performance = units x ideal cycle time / productive time; Quality = good / total units.
- **FDC** (Fault Detection and Classification) means not only "something is wrong" but "which fault it is". Four faults are injected and classified:

| Fault | Real-world cause | Signature | Rule |
|---|---|---|---|
| Temperature drift | heater ageing | slow ramp | mean of last 10 > nominal + 2.5 sigma |
| Vibration spike | loose part | spikes | one sample > nominal + 6 sigma |
| Pressure drop | chamber leak | steady decline | mean of last 5 < nominal - 3 sigma |
| Sensor stuck | sensor failure | flat line | 10 identical readings |

A fault starts on the first hit and clears after 10 consecutive clean samples, so alerts do not flap.

## FDC evaluation

The simulator knows exactly which faults it injected, so detection can be scored. Random faults have random severity (mild ones are hard to see), and the signal includes normal process transients: heater overshoot when a lot starts and a vibration bump on every wafer transfer.

`dotnet run --project src/SmartFactory.Eval` (6 tools, 24 simulated hours, seed 42):

**Naive rules**

| Fault | Injected | Recall | Precision | Mean latency (s) |
|---|---:|---:|---:|---:|
| TemperatureDrift | 164 | 100.0% | 20.2% | 37.8 |
| VibrationSpike | 158 | 100.0% | 87.3% | 5.2 |
| PressureDrop | 162 | 100.0% | 100.0% | 16.3 |
| SensorStuck | 181 | 100.0% | 100.0% | 8.0 |

**Context-aware rules** (ignore drift for 30 s after a lot starts; allow +3 sigma vibration on transfer seconds)

| Fault | Injected | Recall | Precision | Mean latency (s) |
|---|---:|---:|---:|---:|
| TemperatureDrift | 164 | 100.0% | 95.8% | 43.1 |
| VibrationSpike | 158 | 93.0% | 100.0% | 10.3 |
| PressureDrop | 162 | 100.0% | 100.0% | 16.3 |
| SensorStuck | 181 | 100.0% | 100.0% | 8.0 |

The naive temperature rule fired on almost every lot start. Knowing the process context fixed precision, at the cost of missing the mildest vibration faults and a few seconds of latency. A test fails the build if any class drops below 0.9 recall or 0.8 precision.

## Reliability design

- **QoS 1 + ACK after commit.** Ingest turns off auto-acknowledge and ACKs each message only after its batch is committed. A crash before the commit means the broker redelivers.
- **Idempotent writes.** `MessageId` has a unique index with `IGNORE_DUP_KEY = ON`, so redelivered rows are dropped by SQL Server inside the same bulk insert, with no extra code.
- **Persistent sessions.** Ingest connects with `CleanStart=false` and a fixed client id; the broker queues messages while it is down.
- **Shared subscription.** Ingest replicas subscribe to `$share/ingest/...`, so each message goes to one replica. On Kubernetes they run as a StatefulSet so a restarted pod gets its old client id, and its queued session, back.
- **Analyzer reads MQTT directly**, not the database, so alerts fire in milliseconds. It replays the last 5 minutes from the database on start to warm its windows, and restores alert cooldowns from the `Alerts` table.

Both guarantees are integration-tested with Testcontainers (real SQL Server and Mosquitto):

1. Publish 100 messages, stop ingest, publish 100 new + 50 duplicates, restart: exactly 201 rows (including one probe message).
2. Inject a vibration spike on a running tool: an alert row appears in under 5 seconds.

## Quick start

Requirements: Docker Desktop, PowerShell 7.

```powershell
.\init.ps1
```

Creates `.env` with random passwords on first run, then builds and starts everything. Grafana: http://localhost:3300 (port 3000 is often inside a Windows Hyper-V reserved range, so the default is 3300; change `GRAFANA_PORT` in `.env`).

Inject a fault:

```powershell
Invoke-RestMethod -Method Post http://localhost:5080/faults -ContentType application/json -Body '{"machineId":"ETCH-01","type":"VibrationSpike","durationSeconds":60}'
```

Types: `TemperatureDrift`, `VibrationSpike`, `PressureDrop`, `SensorStuck`. Optional `severity` in (0, 1].

LINE alerts: set `LINE_CHANNEL_ACCESS_TOKEN` and `LINE_TO` in `.env`. Without them alerts are only logged and stored.

### Kubernetes (k3d)

Requirements: Docker, `k3d`, `kubectl` (`winget install k3d.k3d Kubernetes.kubectl`).

```powershell
.\scripts\k3d-up.ps1
```

Creates the cluster, builds and imports the images, creates the secret from `.env`, and applies `deploy/` with kustomize: ingest x3 (StatefulSet), analyzer x1 (in-memory FDC state), Grafana on http://localhost:3301. The Grafana and Mosquitto config files are shared with Compose, not copied.

## Load test

```powershell
# .env: MACHINE_COUNT=1000  (1,000 messages/s)
docker compose up -d simulator
Invoke-RestMethod http://localhost:5080/stats   # published / dropped
```

Compare `published` with `SELECT COUNT(*) FROM dbo.Telemetry` after the run.

Measured on a laptop with Docker Desktop (single ingest replica): 1,000 tools for 10 minutes, about 1,000 messages/s. 606,000 telemetry rows and 1,633 lot rows were stored, matching every published message, with zero duplicate `MessageId`s and zero dropped publishes.

## Development

```powershell
dotnet test --filter "Category!=Integration"   # unit tests
dotnet test --filter "Category=Integration"    # needs Docker
python scripts/gen-dashboard.py                # regenerate the Grafana dashboard JSON
```

## Known simplifications

- Grafana reads SQL Server as `sa`. Fine on localhost; add a read-only login before exposing it.
- The analyzer runs as a single replica because FDC windows and cooldowns are in memory. Scaling it out would need partitioning by machine or shared state.
- Sensors are simulated. No PLC / OPC UA / SECS-GEM integration.

## License

MIT
