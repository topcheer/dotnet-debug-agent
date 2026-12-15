using System.Diagnostics;
using DebugAgents;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DemoApi;

/// <summary>
/// Background service that periodically cleans up stale pending orders.
/// Demonstrates IHostedService for the BackgroundServiceInspector, and a scheduled job for get_scheduled_jobs:
/// the service names itself with RegisterScheduledJob (IHostedService carries no schedule of its own) and
/// records every run with RecordJobExecution, which get_scheduled_jobs and get_job_history report.
/// </summary>
public class OrderCleanupService(
    IServiceProvider serviceProvider,
    ILogger<OrderCleanupService> logger,
    TimeSpan? interval = null) : BackgroundService
{
    private readonly TimeSpan _interval = interval ?? TimeSpan.FromMinutes(1);
    private int _cleanupCount;
    private DateTime _lastRun = DateTime.MinValue;
    private DateTime? _nextRun;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("OrderCleanupService started — interval: {Interval} seconds", _interval.TotalSeconds);

        BackgroundServiceInspector.RegisterScheduledJob(nameof(OrderCleanupService), $"every {(int)_interval.TotalSeconds} s", () => _nextRun);
        _nextRun = DateTime.UtcNow + _interval;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_interval, stoppingToken);

                var stopwatch = Stopwatch.StartNew();
                await RunCleanupAsync(stoppingToken);
                BackgroundServiceInspector.RecordJobExecution(nameof(OrderCleanupService), stopwatch.Elapsed, success: true);
                _nextRun = DateTime.UtcNow + _interval;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Error in OrderCleanupService");
                BackgroundServiceInspector.RecordJobExecution(nameof(OrderCleanupService), TimeSpan.Zero, success: false, error: ex.Message);
            }
        }
    }

    private async Task RunCleanupAsync(CancellationToken stoppingToken)
    {
        using var scope = serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderDbContext>();

        var cutoff = DateTime.UtcNow.AddHours(-1);
        var staleOrders = db.Orders
            .Where(o => o.Status == "Pending" && o.CreatedAt < cutoff)
            .ToList();

        if (staleOrders.Count > 0)
        {
            db.Orders.RemoveRange(staleOrders);
            await db.SaveChangesAsync(stoppingToken);
            _cleanupCount += staleOrders.Count;
            logger.LogInformation("Cleaned up {Count} stale pending orders (total cleaned: {Total})", staleOrders.Count, _cleanupCount);
        }

        _lastRun = DateTime.UtcNow;
    }

    public int CleanupCount => _cleanupCount;
    public DateTime LastRun => _lastRun;
}
