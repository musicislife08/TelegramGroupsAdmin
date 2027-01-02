using System.Text.Json;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Npgsql;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Constants;
using TelegramGroupsAdmin.BackgroundJobs.Metrics;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.JobPayloads;

namespace TelegramGroupsAdmin.BackgroundJobs.Jobs;

/// <summary>
/// Job logic to run PostgreSQL database maintenance operations (VACUUM, ANALYZE)
/// Executes VACUUM to reclaim storage and ANALYZE to update query planner statistics
/// </summary>
[DisallowConcurrentExecution]
public class DatabaseMaintenanceJob : IJob
{
    private readonly ILogger<DatabaseMaintenanceJob> _logger;
    private readonly NpgsqlDataSource _dataSource;
    private readonly JobMetrics _jobMetrics;

    public DatabaseMaintenanceJob(ILogger<DatabaseMaintenanceJob> logger, NpgsqlDataSource dataSource, JobMetrics jobMetrics)
    {
        _logger = logger;
        _dataSource = dataSource;
        _jobMetrics = jobMetrics;
    }

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        // Extract payload from merged job data map (covers both trigger and job-level data)
        // Scheduled triggers don't have payloads, manual triggers do
        DatabaseMaintenancePayload payload;

        if (context.MergedJobDataMap.ContainsKey(JobDataKeys.PayloadJson))
        {
            // Manual trigger - deserialize provided payload
            var payloadJson = context.MergedJobDataMap.GetString(JobDataKeys.PayloadJson)!;
            payload = JsonSerializer.Deserialize<DatabaseMaintenancePayload>(payloadJson)
                ?? throw new InvalidOperationException("Failed to deserialize DatabaseMaintenancePayload");
        }
        else
        {
            // Scheduled trigger - use default payload (VACUUM + ANALYZE, no VACUUM FULL)
            payload = new DatabaseMaintenancePayload
            {
                RunVacuum = true,
                RunAnalyze = true,
                RunVacuumFull = false
            };
        }

        await ExecuteAsync(payload, cancellationToken);
    }

    private async Task ExecuteAsync(DatabaseMaintenancePayload payload, CancellationToken cancellationToken)
    {
        const string jobName = "DatabaseMaintenance";
        var startTimestamp = Stopwatch.GetTimestamp();
        var success = false;

        try
        {
            try
            {
                _logger.LogInformation("Database maintenance job started");

                // VACUUM and ANALYZE must run outside of transactions.
                // NpgsqlDataSource.OpenConnectionAsync() returns a pooled connection
                // that is NOT auto-enrolled in ambient transactions.
                await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);

                // Execute maintenance operations based on payload
                if (payload.RunVacuumFull)
                {
                    _logger.LogWarning("Running VACUUM FULL - this will lock tables and may take significant time");
                    await ExecuteMaintenanceCommandAsync(connection, "VACUUM FULL ANALYZE;", cancellationToken);
                }
                else
                {
                    // Standard VACUUM and ANALYZE (can run separately or together)
                    if (payload.RunVacuum && payload.RunAnalyze)
                    {
                        _logger.LogInformation("Running VACUUM ANALYZE to reclaim storage and update statistics");
                        await ExecuteMaintenanceCommandAsync(connection, "VACUUM ANALYZE;", cancellationToken);
                    }
                    else if (payload.RunVacuum)
                    {
                        _logger.LogInformation("Running VACUUM to reclaim storage from dead tuples");
                        await ExecuteMaintenanceCommandAsync(connection, "VACUUM;", cancellationToken);
                    }
                    else if (payload.RunAnalyze)
                    {
                        _logger.LogInformation("Running ANALYZE to update query planner statistics");
                        await ExecuteMaintenanceCommandAsync(connection, "ANALYZE;", cancellationToken);
                    }
                }

                _logger.LogInformation("Database maintenance job completed successfully");
                success = true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during database maintenance");
                throw; // Re-throw for retry logic and exception recording
            }
        }
        finally
        {
            var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            _jobMetrics.RecordJobExecution(jobName, success, elapsedMs);
        }
    }

    private async Task ExecuteMaintenanceCommandAsync(NpgsqlConnection connection, string command, CancellationToken cancellationToken)
    {
        var startTime = DateTime.UtcNow;

        await using var cmd = new NpgsqlCommand(command, connection);
        cmd.CommandTimeout = DatabaseMaintenanceConstants.CommandTimeoutSeconds;

        await cmd.ExecuteNonQueryAsync(cancellationToken);

        var duration = DateTime.UtcNow - startTime;
        _logger.LogInformation("Command '{Command}' completed in {Duration:F2} seconds",
            command.TrimEnd(';'), duration.TotalSeconds);
    }
}
