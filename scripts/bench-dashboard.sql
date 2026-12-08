-- Times every Grafana panel query (same SQL as deploy/grafana/dashboards/factory.json).
-- PowerShell:
--   Get-Content scripts/bench-dashboard.sql | docker compose exec -T mssql sh -c '/opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -C -d SmartFactory -W -s "|" -i /dev/stdin'
SET NOCOUNT ON;
DECLARE @runs int = 20, @i int, @t datetime2(7), @machine varchar(32);
SELECT TOP 1 @machine = MachineId FROM dbo.Telemetry WHERE Ts > DATEADD(minute, -1, SYSUTCDATETIME()) ORDER BY MachineId;
DECLARE @from datetime2(3) = DATEADD(minute, -30, SYSUTCDATETIME()), @to datetime2(3) = SYSUTCDATETIME();
CREATE TABLE #r (Panel varchar(40), Ms float);
CREATE TABLE #sink (a varchar(64), b float);

SET @i = 0;
WHILE @i < @runs BEGIN
    SET @t = SYSDATETIME();
    INSERT #sink (a, b) SELECT MachineId, Temperature FROM (
        SELECT *, ROW_NUMBER() OVER (PARTITION BY MachineId ORDER BY Ts DESC) AS rn
        FROM dbo.Telemetry WHERE Ts > DATEADD(minute, -2, SYSUTCDATETIME())) AS x WHERE rn = 1;
    INSERT #r VALUES ('current state', DATEDIFF(microsecond, @t, SYSDATETIME()) / 1000.0);
    TRUNCATE TABLE #sink; SET @i += 1;
END

SET @i = 0;
WHILE @i < @runs BEGIN
    SET @t = SYSDATETIME();
    INSERT #sink (a) SELECT DISTINCT MachineId FROM dbo.Telemetry WHERE Ts > DATEADD(minute, -5, SYSUTCDATETIME());
    INSERT #r VALUES ('machine variable', DATEDIFF(microsecond, @t, SYSDATETIME()) / 1000.0);
    TRUNCATE TABLE #sink; SET @i += 1;
END

SET @i = 0;
WHILE @i < @runs BEGIN
    SET @t = SYSDATETIME();
    INSERT #sink (a, b) SELECT CONVERT(varchar(64), Ts, 126), Temperature
        FROM dbo.Telemetry WHERE MachineId = @machine AND Ts >= @from AND Ts <= @to;
    INSERT #r VALUES ('sensor trace (x4 panels)', DATEDIFF(microsecond, @t, SYSDATETIME()) / 1000.0);
    TRUNCATE TABLE #sink; SET @i += 1;
END

SET @i = 0;
WHILE @i < @runs BEGIN
    SET @t = SYSDATETIME();
    INSERT #sink (a, b) SELECT MachineId, AVG(Oee) FROM dbo.OeeMinute
        WHERE Minute > DATEADD(minute, -15, SYSUTCDATETIME()) GROUP BY MachineId;
    INSERT #r VALUES ('OEE 15-min average', DATEDIFF(microsecond, @t, SYSDATETIME()) / 1000.0);
    TRUNCATE TABLE #sink; SET @i += 1;
END

SELECT (SELECT COUNT(DISTINCT MachineId) FROM dbo.Telemetry WHERE Ts > DATEADD(minute, -1, SYSUTCDATETIME())) AS ActiveMachines,
       (SELECT COUNT_BIG(*) FROM dbo.Telemetry) AS TelemetryRows;
SELECT Panel,
       CAST(AVG(Ms) AS decimal(10, 1)) AS AvgMs,
       CAST(MAX(p95) AS decimal(10, 1)) AS P95Ms
FROM (SELECT Panel, Ms, PERCENTILE_CONT(0.95) WITHIN GROUP (ORDER BY Ms) OVER (PARTITION BY Panel) AS p95 FROM #r) AS s
GROUP BY Panel ORDER BY Panel;
