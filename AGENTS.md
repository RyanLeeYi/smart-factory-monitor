# smart-factory-monitor — Agent 入口

半導體設備監控＋FDC 作品集專案（C# / .NET 10）。計畫與決策在 vault `projects/2026-12-智慧工廠監控/`（PLAN、DECISIONS）。

## 規格

- 唯一規格來源：`feature_list.json` 的 `acceptance`。改 acceptance 需重新簽核。
- 正在做的條目寫在 `.harness/current_feature`。

## 結構

| 路徑 | 內容 |
|---|---|
| `src/SmartFactory.Shared` | 訊息契約、機台規格、MQTT 連線、DB schema |
| `src/SmartFactory.Simulator` | 機台模擬器＋故障注入 API |
| `src/SmartFactory.Ingest` | MQTT → MSSQL（寫入後 ACK、去重） |
| `src/SmartFactory.Analyzer` | FDC、告警、OEE 彙總、保留期清理 |
| `src/SmartFactory.Eval` | FDC 離線評估（precision／recall） |
| `tests/SmartFactory.Tests` | xUnit；`Integration` 類別需要 Docker |
| `deploy/` | compose 用的 mosquitto／grafana 設定、k8s YAML |

## 指令

- 建置：`dotnet build`
- 單元測試：`dotnet test --filter "Category!=Integration"`
- 整合測試（需 Docker）：`dotnet test --filter "Category=Integration"`
- 評估：`dotnet run --project src/SmartFactory.Eval`
- 整套起來：`./init.ps1`

## 規則

- 密鑰只放 `.env`（gitignore）或 K8s Secret，不進 repo。
- 純邏輯（模擬、OEE、FDC、告警）不依賴 IO，必須能用單元測試覆蓋。
