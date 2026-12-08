"""Generates deploy/grafana/dashboards/factory.json. Re-run after editing; the JSON is committed."""
import json, pathlib

DS = {"type": "mssql", "uid": "smartfactory-mssql"}
REDIS = {"type": "redis-datasource", "uid": "smartfactory-redis"}
LIVE = ["State", "LotId", "Temperature", "Pressure", "Vibration", "Ts"]
# After transpose + join, each column is named "<frame name> <header>", e.g. "hgetall State".
LIVE_LABELS = {"Field": "機台", **{f"hgetall {k}": v for k, v in {
    "State": "狀態", "LotId": "Lot", "Temperature": "溫度", "Pressure": "壓力", "Vibration": "震動", "Ts": "更新時間"}.items()}}

def target(sql, fmt="table", ref="A"):
    return {"refId": ref, "datasource": DS, "format": fmt, "rawQuery": True, "editorMode": "code", "rawSql": sql}

def panel(pid, title, ptype, grid, targets, **extra):
    p = {"id": pid, "title": title, "type": ptype, "datasource": DS, "gridPos": grid, "targets": targets}
    p.update(extra)
    return p

def grid(x, y, w, h):
    return {"x": x, "y": y, "w": w, "h": h}

PCT = {"unit": "percent", "min": 0, "max": 100,
       "thresholds": {"mode": "absolute", "steps": [
           {"color": "red", "value": None}, {"color": "yellow", "value": 60}, {"color": "green", "value": 85}]}}

STATE_COLORS = {"type": "value", "options": {
    "Productive": {"color": "green", "index": 0},
    "Standby": {"color": "yellow", "index": 1},
    "UnscheduledDown": {"color": "red", "index": 2},
    "ScheduledDown": {"color": "blue", "index": 3},
    "Engineering": {"color": "purple", "index": 4},
    "NonScheduled": {"color": "gray", "index": 5}}}

panels = [
    panel(1, "OEE（最近 15 分鐘平均）", "bargauge", grid(0, 0, 12, 8), [target("""
SELECT MachineId, AVG(Oee) * 100 AS OEE
FROM dbo.OeeMinute
WHERE Minute > DATEADD(minute, -15, SYSUTCDATETIME())
GROUP BY MachineId ORDER BY MachineId""")],
        fieldConfig={"defaults": PCT, "overrides": []},
        options={"orientation": "horizontal", "displayMode": "gradient", "showUnfilled": True,
                 "reduceOptions": {"values": True, "calcs": [], "fields": "/^OEE$/"}}),
    # Reads Redis, not SQL (F13): one hash per field, field name = machine id.
    panel(2, "機台目前狀態（SEMI E10，Redis）", "table", grid(12, 0, 12, 8),
        [{"refId": f, "datasource": REDIS, "type": "command", "command": "hgetall", "keyName": f"live:{f}"} for f in LIVE],
        datasource=REDIS,
        transformations=[
            {"id": "transpose", "options": {}},
            {"id": "joinByField", "options": {"byField": "Field", "mode": "outer"}},
            {"id": "organize", "options": {"renameByName": LIVE_LABELS}},
        ],
        fieldConfig={"defaults": {}, "overrides": [{"matcher": {"id": "byName", "options": "狀態"}, "properties": [
            {"id": "mappings", "value": [STATE_COLORS]},
            {"id": "custom.cellOptions", "value": {"type": "color-background"}}]}]}),
    panel(3, "OEE 趨勢（每分鐘）", "timeseries", grid(0, 8, 24, 8), [target("""
SELECT Minute AS time, MachineId AS metric, Oee * 100 AS value
FROM dbo.OeeMinute WHERE $__timeFilter(Minute) ORDER BY Minute""", "time_series")],
        fieldConfig={"defaults": {"unit": "percent", "min": 0, "max": 100}, "overrides": []}),
]

sensors = [("Temperature", "溫度"), ("Pressure", "壓力"), ("Vibration", "震動"), ("Rpm", "轉速")]
for i, (col, label) in enumerate(sensors):
    panels.append(panel(10 + i, f"$machine {label}", "timeseries", grid(i * 6, 16, 6, 8), [target(f"""
SELECT Ts AS time, {col} AS [{label}]
FROM dbo.Telemetry WHERE MachineId = '$machine' AND $__timeFilter(Ts) ORDER BY Ts""", "time_series")],
        fieldConfig={"defaults": {"custom": {"lineWidth": 1}}, "overrides": []},
        options={"legend": {"showLegend": False}}))

panels.append(panel(15, "$machine 每片晶圓各 step 溫度平均", "timeseries", grid(0, 24, 24, 8), [target("""
SELECT EndedAt AS time, Step AS metric, Mean AS value
FROM dbo.StepSummary
WHERE MachineId = '$machine' AND Sensor = 'Temperature' AND $__timeFilter(EndedAt)
ORDER BY EndedAt""", "time_series")],
    fieldConfig={"defaults": {"custom": {"drawStyle": "points", "pointSize": 5}}, "overrides": []}))

panels += [
    panel(20, "最近告警", "table", grid(0, 32, 14, 9), [target("""
SELECT TOP 30 Ts AS [時間], MachineId AS [機台], FaultType AS [故障], Kind AS [類型], Message AS [訊息]
FROM dbo.Alerts ORDER BY Ts DESC""")],
        fieldConfig={"defaults": {}, "overrides": [{"matcher": {"id": "byName", "options": "類型"}, "properties": [
            {"id": "mappings", "value": [{"type": "value", "options": {
                "Fault": {"color": "red", "index": 0}, "Recovery": {"color": "green", "index": 1}}}]},
            {"id": "custom.cellOptions", "value": {"type": "color-text"}}]}]}),
    panel(21, "最近 lot 良率", "table", grid(14, 32, 10, 9), [target("""
SELECT TOP 30 CompletedAt AS [完成時間], MachineId AS [機台], LotId AS [Lot], Good AS [良品], Bad AS [不良], Yield * 100 AS [良率]
FROM dbo.Lots ORDER BY CompletedAt DESC""")],
        fieldConfig={"defaults": {}, "overrides": [{"matcher": {"id": "byName", "options": "良率"}, "properties": [
            {"id": "unit", "value": "percent"}, {"id": "decimals", "value": 1},
            {"id": "thresholds", "value": {"mode": "absolute", "steps": [
                {"color": "red", "value": None}, {"color": "yellow", "value": 90}, {"color": "green", "value": 96}]}},
            {"id": "custom.cellOptions", "value": {"type": "color-text"}}]}]}),
]

for p in panels:
    for t in p["targets"]:
        if "rawSql" in t:
            t["rawSql"] = t["rawSql"].strip()

dashboard = {
    "uid": "smart-factory", "title": "Smart Factory — 設備監控與 FDC", "schemaVersion": 39,
    "refresh": "5s", "time": {"from": "now-30m", "to": "now"}, "timezone": "browser",
    "templating": {"list": [{
        "name": "machine", "label": "機台", "type": "query", "datasource": DS, "refresh": 2,
        "query": "SELECT DISTINCT MachineId FROM dbo.Telemetry WHERE Ts > DATEADD(minute, -5, SYSUTCDATETIME()) ORDER BY MachineId",
        "definition": "machines", "current": {"text": "ETCH-01", "value": "ETCH-01"}}]},
    "panels": panels,
}
out = pathlib.Path(__file__).resolve().parent.parent / "deploy/grafana/dashboards/factory.json"
out.write_text(json.dumps(dashboard, ensure_ascii=False, indent=2), encoding="utf-8")
print(f"wrote {out}")
