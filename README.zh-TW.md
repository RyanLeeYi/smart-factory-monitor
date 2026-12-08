<div align="center">

# smart-factory-monitor

**模擬晶圓廠的設備監控與故障偵測（FDC）**

[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![SQL Server](https://img.shields.io/badge/SQL%20Server-2022-CC2927?logo=microsoftsqlserver&logoColor=white)](https://www.microsoft.com/sql-server)
[![MQTT](https://img.shields.io/badge/MQTT-Mosquitto-660066?logo=eclipsemosquitto&logoColor=white)](https://mosquitto.org/)
[![Kubernetes](https://img.shields.io/badge/Kubernetes-k3d-326CE5?logo=kubernetes&logoColor=white)](https://k3d.io/)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

[概覽](#概覽) • [快速開始](#快速開始) • [運作方式](#運作方式) • [故障偵測評估](#故障偵測評估) • [可靠性](#可靠性) • [開發](#開發)

[English](README.md)

![Grafana 看板：各機台 OEE、SEMI E10 狀態、OEE 趨勢、感測值曲線、告警與 lot 良率](docs/dashboard.png)

</div>

## 概覽

6 台模擬機台（蝕刻、薄膜沉積、微影）每秒透過 MQTT 送出感測資料。系統把資料存進 SQL Server、每分鐘算一次 OEE、偵測並分類四種故障、推送 LINE 告警，全部畫在 Grafana 看板上。

這是一個作品集專案：把晶圓廠設備監控系統的核心做成可以測試的完整版本，數字都是實際量測，不是宣稱。

- **SEMI E10 狀態與 OEE**：生產、待機、非計畫停機等狀態，每分鐘彙總成稼動率、效能、良率。
- **故障偵測與分類**：四種故障，用規則加統計判斷，對照注入紀錄打分數：各類 recall 93–100%、precision 95.8–100%。
- **至少一次送達的資料接收**：寫入成功才 ACK，加上冪等唯一索引。每秒 1,000 筆跑 10 分鐘，零遺失、零重複。
- **不洗版的告警**：偵測到後毫秒級送出，同一機台同一故障 10 分鐘內只發一次，解除時發恢復通知。
- **一行指令啟動**：筆電用 Docker Compose，Kubernetes 用 kustomize。

## 快速開始

### 需要的工具

- [Docker Desktop](https://www.docker.com/products/docker-desktop/)
- [PowerShell 7](https://learn.microsoft.com/powershell/scripting/install/installing-powershell)
- [.NET 10 SDK](https://dotnet.microsoft.com/download)（只有跑測試或評估時需要）

### 用 Docker Compose 啟動

```powershell
git clone https://github.com/RyanLeeYi/smart-factory-monitor.git
cd smart-factory-monitor
.\init.ps1
```

第一次執行會產生帶隨機密碼的 `.env`，然後建置並啟動 SQL Server、Mosquitto、三個服務和 Grafana。

看板在 http://localhost:3300（免登入檢視）。第一個完整分鐘結束後就會出現 OEE。

> [!NOTE]
> Windows 常把 3000 劃進 Hyper-V 保留範圍，所以 Grafana 預設用 3300。要換 port 就改 `.env` 的 `GRAFANA_PORT`。

### 手動注入故障

模擬器本身會隨機產生故障。想自己觸發：

```powershell
Invoke-RestMethod -Method Post http://localhost:5080/faults -ContentType application/json `
  -Body '{"machineId":"ETCH-01","type":"VibrationSpike","durationSeconds":60}'
```

| 欄位 | 可用值 |
|---|---|
| `machineId` | `ETCH-01`、`ETCH-02`、`CVD-01`、`CVD-02`、`LITHO-01`、`LITHO-02`（`GET /machines`） |
| `type` | `TemperatureDrift`、`VibrationSpike`、`PressureDrop`、`SensorStuck` |
| `durationSeconds` | 1–3600，預設 120 |
| `severity` | (0, 1]，預設 1。越輕微越難偵測 |

`GET /faults` 列出進行中的故障。告警會在一秒內出現在看板的告警表。

### LINE 告警

在 `.env` 填 `LINE_CHANNEL_ACCESS_TOKEN` 和 `LINE_TO`（使用者、群組或聊天室 id），再 `docker compose up -d analyzer`。沒填就只寫 log 和資料庫。

### 在 Kubernetes（k3d）上跑

```powershell
winget install k3d.k3d Kubernetes.kubectl
.\scripts\k3d-up.ps1
```

腳本會建立本機叢集、建置並匯入映像、從 `.env` 建 Secret，再用 kustomize 套用 `deploy/`。Grafana 在 http://localhost:3301。

> [!NOTE]
> Compose 版本已完整實測。k3d 的 manifests 只用 `kubectl kustomize` 驗證過能正確產生，還沒在叢集上實際跑過。

## 運作方式

```mermaid
flowchart LR
    SIM["模擬器<br/>6 台，每秒一筆<br/>POST /faults"] -- "MQTT QoS 1" --> BROKER[(Mosquitto)]
    BROKER -- "共享訂閱<br/>持久 session" --> ING["Ingest<br/>寫入成功才 ACK"]
    BROKER -- "直接訂閱" --> ANA["Analyzer<br/>故障偵測、告警<br/>每分鐘 OEE"]
    ING -- "SqlBulkCopy" --> DB[(SQL Server)]
    ANA --> DB
    ANA -- "推播" --> LINE[LINE]
    ANA -- "每秒最新狀態" --> REDIS[(Redis)]
    DB --> GRAF[Grafana]
    REDIS -- "目前狀態面板" --> GRAF
```

| 專案 | 負責 |
|---|---|
| `SmartFactory.Simulator` | SEMI E10 狀態、25 片一個 lot、良率 98%（故障中 80%）、製程干擾、故障注入 API |
| `SmartFactory.Ingest` | MQTT 寫入 SQL Server，至少一次送達、冪等寫入 |
| `SmartFactory.Analyzer` | 故障偵測、告警冷卻與恢復通知、每分鐘 OEE、原始資料保留期（`Retention:RawDays`，預設 7 天） |
| `SmartFactory.Eval` | 對照注入紀錄離線評估故障偵測 |
| `SmartFactory.Shared` | 訊息格式、機台規格、MQTT 連線、資料表結構 |

### OEE

OEE＝稼動率 × 效能 × 良率，每台機台每分鐘算一次：

- **稼動率**：生產時間／計畫時間。計畫時間依 SEMI E10 定義，不含非排程與計畫停機。
- **效能**：晶圓片數 × 理想週期／生產時間，上限 100%。
- **良率**：良品／總片數。

### 製程情境與每步統計值

每筆資料都帶 `RecipeId`、`Step`、`WaferNo`（例：蝕刻機每片晶圓依序跑 Stabilize、MainEtch、OverEtch、Purge）。晶圓廠的 FDC 與 SPC 是拿「同一份 recipe 的同一步」互相比，不是拿整段時間序列直接比。

每片晶圓做完，Analyzer 對每個 step、每個感測值寫一筆到 `StepSummary`：樣本數、平均、標準差、最小、最大、斜率。這些統計值（summary indicator）就是 SPC 管制圖逐片追蹤的東西，也是做多變量方法（PCA、T²）的前提。它們永久保留；原始資料超過 `Retention:RawDays` 就刪。

### 故障

| 故障 | 現實原因 | 曲線特徵 | 判斷規則 |
|---|---|---|---|
| 溫度漂移 | 加熱器老化 | 緩慢上升 | 近 10 筆平均 > 標準值 + 2.5σ |
| 震動突波 | 零件鬆脫 | 尖刺 | 單筆 > 標準值 + 6σ |
| 壓力下降 | 腔體漏氣 | 持續下滑 | 近 5 筆平均 < 標準值 − 3σ |
| 感測器卡值 | 感測器故障 | 一條直線 | 連續 10 筆完全相同 |

故障在第一次命中時成立，連續 10 筆正常才解除，告警不會來回跳。

## 故障偵測評估

模擬器會記下每一次注入的故障，所以偵測結果可以打分數。隨機故障的強度也是隨機的，訊號裡還混了正常的製程干擾：lot 開始時加熱器過衝，每次換片有一下震動。

```powershell
dotnet run --project src/SmartFactory.Eval   # 6 台、模擬 24 小時、seed 42
```

| 故障 | 注入次數 | 單純規則<br/>recall / precision | 加入製程情境<br/>recall / precision | 平均延遲（秒） |
|---|---:|---:|---:|---:|
| 溫度漂移 | 164 | 100% / **20.2%** | 100% / 95.8% | 43.1 |
| 震動突波 | 158 | 100% / 87.3% | **93.0%** / 100% | 10.3 |
| 壓力下降 | 162 | 100% / 100% | 100% / 100% | 16.3 |
| 感測器卡值 | 181 | 100% / 100% | 100% / 100% | 8.0 |

單純的溫度規則幾乎每次 lot 開始都會誤報。加入製程情境後，lot 開始 30 秒內不判斷溫度漂移，換片那一秒的震動門檻多放寬 3σ。precision 因此回到 95.8%，代價是漏掉最輕微的震動故障、偵測也慢了幾秒。延遲欄是加入情境後的數字。

> [!TIP]
> 任何一類掉到 recall 0.9 或 precision 0.8 以下，單元測試就會失敗。改規則要看數字，不是憑感覺。

## 可靠性

| 機制 | 保證什麼 |
|---|---|
| QoS 1，整批寫入成功後才手動 ACK | 寫入前當掉，broker 會重送 |
| `MessageId` 唯一索引，設 `IGNORE_DUP_KEY = ON` | 重送的資料在同一次批次寫入中由 SQL Server 直接略過 |
| 持久 session（`CleanStart=false`、固定 ClientId） | Ingest 離線期間 broker 幫它排隊 |
| 共享訂閱 `$share/ingest/...` | 每則訊息只送給其中一個 Ingest 副本 |
| Kubernetes 上 Ingest 用 StatefulSet | 重啟的 pod 拿回原本的 ClientId，也就拿回排隊中的訊息 |
| Analyzer 直接訂閱 MQTT | 告警是毫秒級；啟動時從資料庫補讀最近 5 分鐘暖機 |

用真的基礎設施驗證過：

- **重啟測試**（Testcontainers）：發 100 筆、停掉 Ingest、再發 100 筆新的加 50 筆重複的、重啟。資料庫恰好 201 筆（含一筆探測訊息）。
- **延遲測試**（Testcontainers）：對運轉中的機台注入震動突波，5 秒內出現告警；在 Compose 上實測約 0.2 秒。
- **壓力測試**（Compose，Ingest 單一副本）：1,000 台機台跑 10 分鐘，約每秒 1,000 筆。存下 606,000 筆感測資料和 1,633 筆 lot 紀錄，與發送數一筆不差，零重複。

要重做壓測：把 `.env` 的 `MACHINE_COUNT` 改成 1000，`docker compose up -d simulator`，再比對 `GET http://localhost:5080/stats` 和 `dbo.Telemetry` 的筆數。

- **看板查詢速度**（`scripts/bench-dashboard.sql`，每個查詢跑 20 次，平均／p95）：6 台機台時每個面板都在 10 ms 以內。1,000 台跑 30 分鐘（250 萬筆感測資料）後，最慢的面板是 101／126 ms，每 5 秒刷新一次約花 0.4 秒資料庫時間。這個規模單靠 SQL 就夠快。
- **Redis 即時狀態**（經 Grafana `/api/ds/query`，20 次，平均／p95，1,000 台）：「機台目前狀態」面板從 Redis 讀要 81／104 ms，從 SQL 讀要 156／245 ms（其中 SQL 本身 75／109 ms）。加 Redis 不是為了快，而是讓大家一直開著的那個面板，不再去查正被 Ingest 每秒寫入 1,000 筆的資料庫。Analyzer 每秒把每台最新數值寫進 Redis 一次；Redis 掛掉時 FDC、告警、OEE 照常運作，只有那個面板停在最後的值。

## 開發

```powershell
dotnet build
dotnet test --filter "Category!=Integration"   # 35 條單元測試
dotnet test --filter "Category=Integration"    # 2 條整合測試，需要 Docker
python scripts/gen-dashboard.py                # 重新產生 Grafana 看板 JSON
```

```
src/
  SmartFactory.Shared/       訊息格式、機台規格、MQTT、資料表
  SmartFactory.Simulator/    機台模擬＋故障注入 API
  SmartFactory.Ingest/       MQTT -> SQL Server
  SmartFactory.Analyzer/     故障偵測、告警、OEE、保留期
  SmartFactory.Eval/         故障偵測評估
tests/SmartFactory.Tests/    xUnit＋Testcontainers
deploy/                      Mosquitto、Grafana 設定、k8s manifests（Compose 與 kustomize 共用）
```

> [!WARNING]
> Grafana 用 `sa` 讀資料庫；Analyzer 只跑一個副本，因為偵測視窗和冷卻狀態在記憶體裡。本機展示沒問題，要往外推就得建唯讀帳號、按機台分區。感測資料是模擬的，沒有串接 PLC、OPC UA 或 SECS/GEM。
