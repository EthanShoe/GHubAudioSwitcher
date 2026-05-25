using GHubAudioSwitcher;
using Serilog;
using Serilog.Events;

var logPath = Path.Combine(AppContext.BaseDirectory, "logs", "log-.txt");
Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);

var appConfig = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: true)
    .Build();

var minLevel = Enum.TryParse<LogEventLevel>(
    appConfig["Serilog:MinimumLevel"], out var lvl) ? lvl : LogEventLevel.Information;

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Is(minLevel)
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
    .WriteTo.File(
        logPath,
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 7,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
    .CreateLogger();

try
{
    Log.Information("Starting GHub Audio Switcher. Log path: {LogPath}", logPath);

    var builder = Host.CreateApplicationBuilder(args);
    builder.Services.AddWindowsService(options => options.ServiceName = "GHubAudioSwitcher");
    builder.Services.AddSerilog();
    builder.Services.AddSingleton<AudioSwitchService>();
    builder.Services.AddHostedService<Worker>();

    var host = builder.Build();
    await host.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application terminated unexpectedly");
}
finally
{
    await Log.CloseAndFlushAsync();
}
