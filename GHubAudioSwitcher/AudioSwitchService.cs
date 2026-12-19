using System.Text.Json;
using AudioSwitcher.AudioApi;
using AudioSwitcher.AudioApi.CoreAudio;

namespace GHubAudioSwitcher;

public sealed class AudioSwitchService : IDisposable
{
    private readonly ILogger<AudioSwitchService> _logger;
    private readonly string _headsetNameFilter;
    private readonly string _fallbackNameFilter;
    private readonly CoreAudioController _controller;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly string _statePath;
    private readonly IDisposable _deviceChangedSubscription;
    private Guid? _previousDeviceId;

    public AudioSwitchService(ILogger<AudioSwitchService> logger, IConfiguration config)
    {
        _logger = logger;
        _headsetNameFilter = config["GHub:HeadsetNameFilter"] ?? "PRO X Wireless";
        _fallbackNameFilter = config["GHub:FallbackNameFilter"] ?? "";
        _statePath = Path.Combine(AppContext.BaseDirectory, "state.json");
        _controller = new CoreAudioController();
        _deviceChangedSubscription = _controller.AudioDeviceChanged.Subscribe(
            new ActionObserver<DeviceChangedArgs>(OnAudioDeviceChanged));
    }

    private void OnAudioDeviceChanged(DeviceChangedArgs args)
    {
        if (args is not DefaultDeviceChangedArgs defaultArgs) return;
        if (!defaultArgs.IsDefault) return;
        if (defaultArgs.Device.DeviceType != DeviceType.Playback) return;
        if (defaultArgs.Device.FullName.Contains(_headsetNameFilter, StringComparison.OrdinalIgnoreCase)) return;

        var id = defaultArgs.Device.Id;
        _previousDeviceId = id;
        SaveState(new AppState { LastNonHeadsetDefaultDeviceId = id });
        _logger.LogDebug("Default playback changed to '{Device}' — saved as revert target", defaultArgs.Device.FullName);
    }

    public async Task OnHeadsetConnectedAsync()
    {
        await _lock.WaitAsync();
        try
        {
            var allDevices = _controller.GetPlaybackDevices().ToList();
            var headset = allDevices.FirstOrDefault(d =>
                d.FullName.Contains(_headsetNameFilter, StringComparison.OrdinalIgnoreCase));

            if (headset == null)
            {
                _logger.LogWarning(
                    "Headset connected but '{Filter}' not found in playback devices. Available: [{Devices}]",
                    _headsetNameFilter,
                    string.Join(", ", allDevices.Select(d => d.FullName)));
                return;
            }

            var current = _controller.DefaultPlaybackDevice;
            if (current?.Id == headset.Id)
            {
                _logger.LogInformation("'{Headset}' is already the default device — skipping switch", headset.FullName);
                SetDefaultCommunications(headset);
                return;
            }

            _previousDeviceId = current?.Id;
            _logger.LogInformation(
                "Headset on — switching default playback from '{Previous}' to '{Headset}'",
                current?.FullName ?? "none", headset.FullName);

            headset.SetAsDefault();
            SetDefaultCommunications(headset);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to switch to headset");
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task OnHeadsetDisconnectedAsync()
    {
        await _lock.WaitAsync();
        try
        {
            var allDevices = _controller.GetPlaybackDevices().ToList();

            CoreAudioDevice? previous = null;
            if (_previousDeviceId != null)
            {
                previous = allDevices.FirstOrDefault(d => d.Id == _previousDeviceId.Value);
                if (previous == null)
                    _logger.LogWarning("Headset off — previous device {Id} no longer available, trying fallback", _previousDeviceId.Value);
            }

            if (previous == null)
            {
                previous = FindFallbackDevice(allDevices);

                if (previous == null)
                {
                    _logger.LogWarning("Headset off — no revert target found");
                    return;
                }

                _logger.LogInformation("Headset off — no previous device stored, reverting to '{Device}'", previous.FullName);
            }

            _logger.LogInformation("Headset off — reverting default playback to '{Device}'", previous.FullName);
            previous.SetAsDefault();
            SetDefaultCommunications(previous);
            _previousDeviceId = null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to revert to previous device");
        }
        finally
        {
            _lock.Release();
        }
    }

    // Discord's "Default" output follows the Windows default communications device,
    // which SetAsDefault() does not change.
    private void SetDefaultCommunications(CoreAudioDevice device)
    {
        if (device.IsDefaultCommunicationsDevice) return;

        if (device.SetAsDefaultCommunications())
            _logger.LogInformation("Default communications device set to '{Device}'", device.FullName);
        else
            _logger.LogWarning("Could not set default communications device to '{Device}'", device.FullName);
    }

    // Called at startup: if the headset is already the default, seed _previousDeviceId
    // from the persisted state file, falling back to heuristic if no state exists.
    public void InitializePreviousDeviceIfHeadsetIsDefault()
    {
        try
        {
            var current = _controller.DefaultPlaybackDevice;
            if (current == null ||
                !current.FullName.Contains(_headsetNameFilter, StringComparison.OrdinalIgnoreCase))
                return;

            var allDevices = _controller.GetPlaybackDevices().ToList();

            // Try persisted state first
            var state = LoadState();
            if (state?.LastNonHeadsetDefaultDeviceId is Guid savedId)
            {
                var saved = allDevices.FirstOrDefault(d => d.Id == savedId);
                if (saved != null)
                {
                    _previousDeviceId = savedId;
                    _logger.LogInformation(
                        "Headset is already default at startup — restored revert target '{Device}' from state",
                        saved.FullName);
                    return;
                }
                _logger.LogWarning(
                    "Headset is already default at startup — saved device {Id} no longer available, falling back to heuristic",
                    savedId);
            }

            // Heuristic fallback for first-ever run or stale state
            var fallback = FindFallbackDevice(allDevices, current.Id);
            if (fallback != null)
            {
                _previousDeviceId = fallback.Id;
                _logger.LogInformation(
                    "Headset is already default at startup — storing fallback '{Fallback}' (heuristic)",
                    fallback.FullName);
            }
            else
            {
                _logger.LogInformation(
                    "Headset is already default at startup — no other device to store as fallback");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to initialize previous-device fallback at startup");
        }
    }

    private CoreAudioDevice? FindFallbackDevice(List<CoreAudioDevice> devices, Guid? excludeId = null)
    {
        bool IsVirtual(CoreAudioDevice d) =>
            d.FullName.Contains("mirroring", StringComparison.OrdinalIgnoreCase) ||
            d.FullName.Contains("virtual", StringComparison.OrdinalIgnoreCase);

        bool IsHeadset(CoreAudioDevice d) =>
            d.FullName.Contains(_headsetNameFilter, StringComparison.OrdinalIgnoreCase);

        bool MatchesFallbackFilter(CoreAudioDevice d) =>
            string.IsNullOrEmpty(_fallbackNameFilter) ||
            d.FullName.Contains(_fallbackNameFilter, StringComparison.OrdinalIgnoreCase);

        bool BaseFilter(CoreAudioDevice d) =>
            (excludeId == null || d.Id != excludeId.Value) &&
            !IsHeadset(d) &&
            MatchesFallbackFilter(d);

        return devices.FirstOrDefault(d => BaseFilter(d) && !IsVirtual(d))
            ?? devices.FirstOrDefault(d => BaseFilter(d));
    }

    private void SaveState(AppState state)
    {
        try
        {
            File.WriteAllText(_statePath, JsonSerializer.Serialize(state, AppStateContext.Default.AppState));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save state");
        }
    }

    private AppState? LoadState()
    {
        try
        {
            if (!File.Exists(_statePath)) return null;
            var json = File.ReadAllText(_statePath);
            return JsonSerializer.Deserialize(json, AppStateContext.Default.AppState);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load state");
            return null;
        }
    }

    public void Dispose()
    {
        _deviceChangedSubscription.Dispose();
        _controller.Dispose();
        _lock.Dispose();
    }
}

public sealed class AppState
{
    public Guid? LastNonHeadsetDefaultDeviceId { get; set; }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(AppState))]
internal sealed partial class AppStateContext : System.Text.Json.Serialization.JsonSerializerContext { }

file sealed class ActionObserver<T>(Action<T> onNext) : IObserver<T>
{
    public void OnNext(T value) => onNext(value);
    public void OnError(Exception error) { }
    public void OnCompleted() { }
}
