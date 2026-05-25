namespace GHubAudioSwitcher;

public sealed class Worker(
    ILoggerFactory loggerFactory,
    AudioSwitchService audioSwitchService) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        loggerFactory.CreateLogger<Worker>().LogInformation("GHub Audio Switcher started");
        return new GHubHidMonitor(
                loggerFactory.CreateLogger<GHubHidMonitor>(),
                audioSwitchService)
            .RunAsync(stoppingToken);
    }
}
