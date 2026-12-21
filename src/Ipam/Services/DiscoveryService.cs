namespace Ipam.Services;

/// <summary>Background loop that triggers a discovery scan every PollIntervalSeconds.</summary>
public class DiscoveryService : BackgroundService
{
    private readonly DiscoveryCoordinator _coordinator;
    private readonly IpamSettings _settings;
    private readonly ILogger<DiscoveryService> _logger;

    public DiscoveryService(DiscoveryCoordinator coordinator, IpamSettings settings, ILogger<DiscoveryService> logger)
    {
        _coordinator = coordinator;
        _settings = settings;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        try { await _coordinator.LoadPersistedInfoAsync(); } catch { }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _coordinator.RunScanAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Discovery scan failed");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(_settings.PollIntervalSeconds), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
