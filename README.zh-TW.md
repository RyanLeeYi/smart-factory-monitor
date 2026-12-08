# smart-factory-monitor — 模擬晶圓廠的設備監控與故障偵測

[English](README.md)

6 台模擬的半導體機台透過 MQTT 送出感測資料。系統把資料存進 SQL Server，每分鐘算一次 OEE（整體設備效率），偵測並分類四種故障（FDC），用 LINE 推送告警，全部畫在 Grafana 看板上。一行指令用 Docker Compose 起整套，另一行指令跑在本機 Kubernetes（k3d）上。

> 這是一個作品集專案，目的是把晶圓廠設備監控系統的核心做成可以測試的完整版本：可靠的資料接收、SEMI E10 機台狀態、OEE、可量化 precision／recall 的故障偵測，以及在 Kubernetes 上水平擴展。

![demo](docs/demo.gif)

## 架構

```mermaid
flowchart LR
    SIM["模擬器<br/>6 台機台，每秒一筆<br/>POST /faults"] -- "MQTT QoS 1" --> BROKER[(Mosquitto)]
    BROKER -- "共享訂閱<br/>持久 session" --> ING["Ingest x3<br/>寫入成功才 ACK"]
    BROKER -- "直接訂閱" --> ANA["Analyzer<br/>故障偵測＋告警<br/>每分鐘 OEE"]
    ING --> DB[(SQL Server)]
    ANA --> DB
    ANA -- "推播" --> LINE[LINE]
    DB --> GRAF[Grafana]
```

## 領域知識

- **SEMI E10**：把機台時間分成生產、待機、工程、計畫停機、非計畫停機、非排程。計畫時間不含最後兩類之外的停機與非排程，OEE 的稼動率以此為分母。
- **OEE**＝稼動率 × 效能 × 良率。稼動率＝生產時間／計畫時間；效能＝產出片數 × 理想週期／生產時間；良率＝良品／總片數。
- **FDC**（故障偵測與分類）：不只發現「有問題」，還要說出「是哪一種問題」。

| 故障 | 現實原因 | 曲線特徵 | 判斷規則 |
|---|---|---|---|
| 溫度漂移 | 加熱器老化 | 緩慢上升 | 近 10 筆平均 > 標準值 + 2.5σ |
| 震動突波 | 零件鬆脫 | 尖刺 | 單筆 > 標準值 + 6σ |
| 壓力下降 | 腔體漏氣 | 持續下滑 | 近 5 筆平均 < 標準值 − 3σ |
| 感測器卡值 | 感測器故障 | 一條直線 | 連續 10 筆完全相同 |

故障在第一次命中時成立，連續 10 筆正常才解除，告警不會來回跳。

## 故障偵測評估

模擬器知道自己注入了哪些故障，所以偵測結果可以打分數。隨機故障的強度也是隨機的（輕微的故障很難看出來），訊號裡還混了正常的製程干擾：lot 開始時加熱器會過衝，每次換片會有一下震動。

`dotnet run --project src/SmartFactory.Eval`（6 台機台、模擬 24 小時、seed 42）：

**單純規則**

| 故障 | 注入次數 | Recall | Precision | 平均偵測延遲（秒） |
|---|---:|---:|---:|---:|
| 溫度漂移 | 164 | 100.0% | 20.2% | 37.8 |
| 震動突波 | 158 | 100.0% | 87.3% | 5.2 |
| 壓力下降 | 162 | 100.0% | 100.0% | 16.3 |
| 感測器卡值 | 181 | 100.0% | 100.0% | 8.0 |

**加入製程情境**（lot 開始後 30 秒內不判溫度漂移；換片那一秒的震動門檻放寬 3σ）

| 故障 | 注入次數 | Recall | Precision | 平均偵測延遲（秒） |
|---|---:|---:|---:|---:|
| 溫度漂移 | 164 | 100.0% | 95.8% | 43.1 |
| 震動突波 | 158 | 93.0% | 100.0% | 10.3 |
| 壓力下降 | 162 | 100.0% | 100.0% | 16.3 |
| 感測器卡值 | 181 | 100.0% | 100.0% | 8.0 |

單純的溫度規則幾乎每次 lot 開始都會誤報。加入製程情境後 precision 救回來了，代價是漏掉最輕微的震動故障，偵測也慢了幾秒。任何一類掉到 recall 0.9 或 precision 0.8 以下，測試就會失敗。

## 可靠性設計

- **QoS 1＋寫入成功才 ACK**：Ingest 關掉自動確認，整批寫進資料庫後才逐筆 ACK。寫入前當掉，broker 會重送。
- **冪等寫入**：`MessageId` 建唯一索引並設 `IGNORE_DUP_KEY = ON`，重送的資料在同一次批次寫入中由 SQL Server 直接略過，不需要額外程式碼。
- **持久 session**：Ingest 用 `CleanStart=false` 和固定的 ClientId 連線，離線期間 broker 會幫它排隊。
- **共享訂閱**：多個 Ingest 副本訂閱 `$share/ingest/...`，每則訊息只送給其中一個。在 Kubernetes 上用 StatefulSet 部署，重啟的 pod 拿回原本的 ClientId，也就拿回排隊中的訊息。
- **Analyzer 直接訂閱 MQTT**，不經過資料庫，告警是毫秒級。啟動時從資料庫補讀最近 5 分鐘暖機，並從 `Alerts` 表還原告警冷卻狀態。

兩項保證都用 Testcontainers（真的 SQL Server 和 Mosquitto）寫成整合測試：

1. 發 100 筆、停掉 Ingest、再發 100 筆新的加 50 筆重複的、重啟：資料庫恰好 201 筆（含一筆探測訊息）。
2. 對運轉中的機台注入震動突波：5 秒內出現告警。

## 快速開始

需要 Docker Desktop 和 PowerShell 7。

```powershell
.\init.ps1
```

第一次執行會產生帶隨機密碼的 `.env`，然後建置並啟動全部服務。Grafana：http://localhost:3300（Windows 常把 3000 劃進 Hyper-V 保留範圍，所以預設用 3300，可在 `.env` 的 `GRAFANA_PORT` 修改）。

手動注入故障：

```powershell
Invoke-RestMethod -Method Post http://localhost:5080/faults -ContentType application/json -Body '{"machineId":"ETCH-01","type":"VibrationSpike","durationSeconds":60}'
```

LINE 告警：在 `.env` 填 `LINE_CHANNEL_ACCESS_TOKEN` 和 `LINE_TO`。沒填就只寫 log 和資料庫。

### Kubernetes（k3d）

需要 Docker、`k3d`、`kubectl`（`winget install k3d.k3d Kubernetes.kubectl`）。

```powershell
.\scripts\k3d-up.ps1
```

建立叢集、建置並匯入映像、從 `.env` 建 Secret，再用 kustomize 套用 `deploy/`：Ingest 3 副本（StatefulSet）、Analyzer 1 副本（偵測狀態在記憶體），Grafana 在 http://localhost:3301。Grafana 和 Mosquitto 的設定檔與 Compose 共用，沒有複製一份。

## 壓力測試

把 `.env` 的 `MACHINE_COUNT` 改成 1000（每秒 1,000 筆），`docker compose up -d simulator`，跑完比對 `http://localhost:5080/stats` 的 `published` 和資料庫筆數。

在筆電的 Docker Desktop 上實測（Ingest 單一副本）：1,000 台機台跑 10 分鐘，約每秒 1,000 筆。資料庫存下 606,000 筆感測資料和 1,633 筆 lot 紀錄，與發送數一筆不差，`MessageId` 零重複，發送端零丟棄。

## 已知的簡化

- Grafana 用 `sa` 讀資料庫。只在本機跑沒問題，要對外開放前應該建唯讀帳號。
- Analyzer 只跑一個副本，因為偵測視窗和冷卻狀態在記憶體裡。要擴展就得按機台分區或共享狀態。
- 感測資料是模擬的，沒有串接 PLC、OPC UA 或 SECS/GEM。

## 授權

MIT
