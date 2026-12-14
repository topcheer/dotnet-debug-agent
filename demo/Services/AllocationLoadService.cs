using System.Runtime.CompilerServices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DemoApi;

/// <summary>
/// Background service that allocates a steady, small load (about 1 MB/s in short-lived buffers) so the debug
/// agent's <c>get_alloc_profile</c> has a real allocation site to attribute inside a window.
/// </summary>
public class AllocationLoadService(ILogger<AllocationLoadService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("AllocationLoadService started — about 1 MB/s in short-lived buffers (for get_alloc_profile)");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                for (var i = 0; i < 20; i++)
                {
                    BuildPayload(i);
                    await Task.Delay(50, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    // The allocation site: one 64 KB buffer per call, built and dropped at once.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long BuildPayload(int seed)
    {
        var buffer = new byte[64 * 1024];
        buffer[0] = (byte)seed;
        buffer[^1] = (byte)(seed >> 8);
        return buffer.Length;
    }
}
