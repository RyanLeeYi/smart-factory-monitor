using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace SmartFactory.Shared;

public static class Db
{
    private const string SchemaSql = """
        EXEC sp_getapplock @Resource = 'smartfactory-schema', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 30000;

        IF OBJECT_ID('dbo.Telemetry') IS NULL
        BEGIN
            CREATE TABLE dbo.Telemetry (
                MessageId   uniqueidentifier NOT NULL,
                MachineId   varchar(32)  NOT NULL,
                MachineType varchar(16)  NOT NULL,
                Ts          datetime2(3) NOT NULL,
                State       varchar(20)  NOT NULL,
                Temperature float NOT NULL,
                Pressure    float NOT NULL,
                Vibration   float NOT NULL,
                Rpm         float NOT NULL,
                LotId       varchar(40)  NULL,
                GoodUnits   int NOT NULL,
                BadUnits    int NOT NULL);
            CREATE CLUSTERED INDEX CX_Telemetry_Ts ON dbo.Telemetry (Ts, MachineId);
            -- Redelivered QoS 1 messages are silently dropped instead of failing the batch.
            CREATE UNIQUE NONCLUSTERED INDEX UX_Telemetry_MessageId ON dbo.Telemetry (MessageId) WITH (IGNORE_DUP_KEY = ON);
        END

        -- F11 process context; ALTER (not CREATE) so existing databases upgrade in place.
        IF COL_LENGTH('dbo.Telemetry', 'RecipeId') IS NULL
            ALTER TABLE dbo.Telemetry ADD RecipeId varchar(32) NULL, Step varchar(24) NULL, WaferNo tinyint NULL;

        IF OBJECT_ID('dbo.Lots') IS NULL
        BEGIN
            CREATE TABLE dbo.Lots (
                MessageId   uniqueidentifier NOT NULL,
                MachineId   varchar(32)  NOT NULL,
                LotId       varchar(40)  NOT NULL,
                StartedAt   datetime2(3) NOT NULL,
                CompletedAt datetime2(3) NOT NULL,
                Good        int NOT NULL,
                Bad         int NOT NULL,
                Yield AS CAST(Good AS float) / NULLIF(Good + Bad, 0));
            CREATE CLUSTERED INDEX CX_Lots_CompletedAt ON dbo.Lots (CompletedAt);
            CREATE UNIQUE NONCLUSTERED INDEX UX_Lots_MessageId ON dbo.Lots (MessageId) WITH (IGNORE_DUP_KEY = ON);
        END

        IF OBJECT_ID('dbo.OeeMinute') IS NULL
            CREATE TABLE dbo.OeeMinute (
                MachineId    varchar(32)  NOT NULL,
                Minute       datetime2(0) NOT NULL,
                Availability float NOT NULL,
                Performance  float NOT NULL,
                Quality      float NOT NULL,
                Oee          float NOT NULL,
                Good         int NOT NULL,
                Bad          int NOT NULL,
                CONSTRAINT PK_OeeMinute PRIMARY KEY (MachineId, Minute));

        IF OBJECT_ID('dbo.Alerts') IS NULL
        BEGIN
            CREATE TABLE dbo.Alerts (
                Id        bigint IDENTITY PRIMARY KEY,
                MachineId varchar(32)   NOT NULL,
                FaultType varchar(32)   NOT NULL,
                Kind      varchar(16)   NOT NULL,
                Ts        datetime2(3)  NOT NULL,
                Message   nvarchar(400) NOT NULL);
            CREATE INDEX IX_Alerts_Ts ON dbo.Alerts (Ts);
        END

        -- F12 per-wafer, per-step summary indicators. Not subject to raw-data retention.
        IF OBJECT_ID('dbo.StepSummary') IS NULL
        BEGIN
            CREATE TABLE dbo.StepSummary (
                MachineId varchar(32)  NOT NULL,
                LotId     varchar(40)  NOT NULL,
                WaferNo   tinyint      NOT NULL,
                Step      varchar(24)  NOT NULL,
                Sensor    varchar(16)  NOT NULL,
                N         int   NOT NULL,
                Mean      float NOT NULL,
                Std       float NOT NULL,
                Min       float NOT NULL,
                Max       float NOT NULL,
                Slope     float NOT NULL,
                StartedAt datetime2(3) NOT NULL,
                EndedAt   datetime2(3) NOT NULL,
                CONSTRAINT PK_StepSummary PRIMARY KEY NONCLUSTERED (MachineId, LotId, WaferNo, Step, Sensor));
            CREATE CLUSTERED INDEX CX_StepSummary ON dbo.StepSummary (MachineId, EndedAt);
        END

        EXEC sp_releaseapplock @Resource = 'smartfactory-schema', @LockOwner = 'Session';
        """;

    /// <summary>Creates the database and tables if missing. Safe to call from several services at once.</summary>
    public static async Task EnsureSchemaAsync(string connectionString, ILogger logger, CancellationToken ct)
    {
        var target = new SqlConnectionStringBuilder(connectionString);
        var master = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" };

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using (var conn = new SqlConnection(master.ConnectionString))
                {
                    await conn.OpenAsync(ct);
                    await conn.ExecuteAsync($"""
                        IF DB_ID(@db) IS NULL
                        BEGIN TRY CREATE DATABASE [{target.InitialCatalog.Replace("]", "]]")}] END TRY
                        BEGIN CATCH IF ERROR_NUMBER() <> 1801 THROW; END CATCH
                        """, new { db = target.InitialCatalog });
                }
                await using (var conn = new SqlConnection(connectionString))
                {
                    await conn.OpenAsync(ct);
                    await conn.ExecuteAsync(SchemaSql);
                }
                return;
            }
            catch (SqlException ex) when (attempt < 30 && !ct.IsCancellationRequested)
            {
                // SQL Server takes a while to accept logins after the container starts.
                logger.LogWarning("Database not ready (attempt {Attempt}): {Message}", attempt, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
    }
}
