using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using MultyAudioOutput.Audio;
using MultyAudioOutput.Localization;
using MultyAudioOutput.Platform;
using MultyAudioOutput.Rules;
using MultyAudioOutput.Tray;
using MultyAudioOutput.ViewModels;
using MultyAudioOutput.Views;

namespace MultyAudioOutput;

public sealed record DeviceHotkeyRow(int Number, string DeviceId, string DeviceName, string Hotkey);

/// <summary>Wires the tray icon, flyout, rules, hotkeys and the polling timer together.</summary>
internal sealed class AppController : IAppActions, IDisposable
{
    private const int HotkeyCycleId = 1;
    private const int HotkeyFlyoutId = 2;
    private const int HotkeyCycleBackId = 3;
    private const int DeviceHotkeyIdBase = 100;

    private readonly Application _app;
    private readonly AudioService _audio = new();
    private readonly SettingsStore _store = new();
    private readonly RuleEngine _rules;
    private readonly FlyoutViewModel _flyoutVm;
    private readonly DispatcherTimer _timer;
    private TrayIconService? _tray;
    private HotkeyService? _hotkeys;
    private FlyoutWindow? _flyout;
    private SettingsWindow? _settingsWindow;
    private readonly DispatcherTimer _updateTimer;
    private UpdateInfo? _pendingUpdate;
    private Version? _notifiedVersion;
    private bool _installing;
    private readonly Dictionary<string, int> _deviceHotkeyIds = new(StringComparer.OrdinalIgnoreCase);
    private int _nextDeviceHotkeyId = DeviceHotkeyIdBase;

    public AppController(Application app)
    {
        _app = app;
        _rules = new RuleEngine(_audio, () => Settings);
        _flyoutVm = new FlyoutViewModel(this);
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => Tick();
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = TimeSpan.FromHours(6);
            if (Settings.CheckForUpdates) await CheckForUpdatesAsync(manual: false);
        };
    }

    public AppSettings Settings => _store.Settings;

    public void Start(bool minimized, bool justUpdated = false)
    {
        _store.Load();
        if (string.IsNullOrEmpty(Settings.Language)) Settings.Language = Loc.DefaultLanguage;
        Loc.I.SetLanguage(Settings.Language, userChoice: false);
        Loc.I.LanguageChanged += OnLanguageChanged;
        ThemeService.Apply(_app.Resources);
        AutoStart.RefreshPathIfEnabled();

        _tray = new TrayIconService(ToggleFlyout, OpenSettings, SetLanguage, () => _app.Shutdown());
        _hotkeys = new HotkeyService();
        RegisterHotkeys(showErrors: true);

        _flyout = new FlyoutWindow(_flyoutVm);
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        if (!AudioPolicyConfig.IsSupported)
        {
            _tray.ShowWarning("MultyAudioOutput", Loc.T("tray.unsupported"));
        }
        else if (justUpdated)
        {
            _tray.ShowInfo("MultyAudioOutput", Loc.F("update.done", UpdateService.CurrentVersion.ToString(3)));
        }
        else if (!minimized)
        {
            _tray.ShowInfo(Loc.T("tray.runningTitle"), Loc.T("tray.runningText"));
        }

        Tick();
        _timer.Start();
        _updateTimer.Start();
    }

    // ---------- polling ----------

    private void Tick()
    {
        try
        {
            var devices = _audio.GetDevices();
            _rules.Tick(devices);
            if (_flyout?.IsVisible == true) RefreshFlyout(devices);
        }
        catch (Exception ex)
        {
            Log.Error("Tick", ex);
        }
    }

    private void RefreshFlyout(IReadOnlyList<AudioDevice>? devices = null)
    {
        devices ??= _audio.GetDevices();
        var apps = _audio.GetApps();
        var remembered = Settings.Rules.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _flyoutVm.Update(apps, devices, _audio.GetDefaultDevice(), remembered);
    }

    // ---------- flyout / windows ----------

    public void ToggleFlyout()
    {
        if (_flyout is null) return;
        if (_flyout.IsVisible)
        {
            _flyout.HideFlyout();
            return;
        }
        // The tray click itself deactivates (and hides) the flyout first; don't reopen it.
        if (DateTime.UtcNow - _flyout.LastHiddenAt < TimeSpan.FromMilliseconds(400)) return;
        ShowFlyout();
    }

    public void ShowFlyout()
    {
        if (_flyout is null) return;
        UpdateHotkeyHint();
        try { RefreshFlyout(); }
        catch (Exception ex) { Log.Error("RefreshFlyout", ex); }
        _flyout.ShowFlyout();
    }

    public void OpenSettings()
    {
        _flyout?.HideFlyout();
        if (_settingsWindow is { IsLoaded: true })
        {
            _settingsWindow.Reload();
            _settingsWindow.Activate();
            return;
        }
        _settingsWindow = new SettingsWindow(this);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    // ---------- IAppActions ----------

    public void Route(string key, string displayName, string deviceId)
    {
        var id = string.IsNullOrEmpty(deviceId) ? null : deviceId;
        var pids = _audio.RouteApp(key, id);

        if (id is null || !Settings.RememberChoices)
        {
            Settings.Rules.Remove(key);
            _rules.Forget(key);
        }
        else
        {
            var deviceName = _audio.GetDevices().FirstOrDefault(d => d.Id == id)?.Name ?? "";
            Settings.Rules[key] = new RouteRule { DeviceId = id, DeviceName = deviceName, DisplayName = displayName };
            _rules.MarkApplied(key, pids, id);
        }
        _store.Save();

        if (_flyout?.IsVisible == true)
        {
            // Let the ComboBox finish its selection before refreshing the rows.
            _app.Dispatcher.BeginInvoke(() => RefreshFlyout(), DispatcherPriority.Background);
        }
    }

    public void SetVolume(string key, float volume)
    {
        try { _audio.SetVolume(key, volume); }
        catch (Exception ex) { Log.Error("SetVolume", ex); }
    }

    public void SetMute(string key, bool mute)
    {
        try { _audio.SetMute(key, mute); }
        catch (Exception ex) { Log.Error("SetMute", ex); }
    }

    // ---------- hotkeys ----------

    private void RegisterHotkeys(bool showErrors)
    {
        if (_hotkeys is null) return;
        var failed = new List<string>();
        if (!_hotkeys.Register(HotkeyCycleId, Settings.CycleHotkey, () => CycleForegroundApp(forward: true))) failed.Add(Settings.CycleHotkey);
        if (!_hotkeys.Register(HotkeyCycleBackId, Settings.CycleBackHotkey, () => CycleForegroundApp(forward: false))) failed.Add(Settings.CycleBackHotkey);
        if (!_hotkeys.Register(HotkeyFlyoutId, Settings.FlyoutHotkey, ToggleFlyout)) failed.Add(Settings.FlyoutHotkey);

        foreach (var (deviceId, gesture) in Settings.DeviceHotkeys)
        {
            var id = GetOrCreateDeviceHotkeyId(deviceId);
            if (!_hotkeys.Register(id, gesture, () => SwitchForegroundAppToDevice(deviceId))) failed.Add(gesture);
        }

        if (showErrors && failed.Count > 0)
            _tray?.ShowWarning(Loc.T("tray.hotkeysTitle"), Loc.F("tray.hotkeysFailed", string.Join(", ", failed)));
    }

    private int GetOrCreateDeviceHotkeyId(string deviceId)
    {
        if (!_deviceHotkeyIds.TryGetValue(deviceId, out var id))
        {
            id = _nextDeviceHotkeyId++;
            _deviceHotkeyIds[deviceId] = id;
        }
        return id;
    }

    /// <summary>Moves the app of the foreground window to the next (or previous) output device.</summary>
    private void CycleForegroundApp(bool forward)
    {
        var pid = Native.GetForegroundProcessId();
        if (pid == 0 || pid == Environment.ProcessId) return;
        var info = _audio.GetProcessInfo(pid);
        Log.Info($"CycleForegroundApp: foreground pid={pid}, key={info?.Key ?? "<null>"}, path={info?.Path ?? "<null>"}");
        if (info is null) return;

        var devices = _audio.GetDevices();
        if (devices.Count == 0) return;

        string current = Settings.Rules.TryGetValue(info.Key, out var rule)
            ? rule.DeviceId
            : AudioPolicyConfig.GetDefaultEndpoint(pid);
        if (string.IsNullOrEmpty(current)) current = _audio.GetDefaultDevice()?.Id ?? "";

        int index = devices.FindIndex(d => string.Equals(d.Id, current, StringComparison.OrdinalIgnoreCase));
        int step = forward ? 1 : -1;
        var next = devices[((index + step) % devices.Count + devices.Count) % devices.Count];

        Route(info.Key, info.DisplayName, next.Id);
        if (Settings.ShowNotifications)
            _tray?.ShowInfo(Loc.Name(info.DisplayName), Loc.F("tray.soundTo", Loc.Name(next.Name)));
    }

    /// <summary>Jumps the app of the foreground window straight to the given output device.</summary>
    private void SwitchForegroundAppToDevice(string deviceId)
    {
        var pid = Native.GetForegroundProcessId();
        if (pid == 0 || pid == Environment.ProcessId) return;
        var info = _audio.GetProcessInfo(pid);
        if (info is null) return;

        var device = _audio.GetDevices().FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
        if (device is null) return;

        Route(info.Key, info.DisplayName, device.Id);
        if (Settings.ShowNotifications)
            _tray?.ShowInfo(Loc.Name(info.DisplayName), Loc.F("tray.soundTo", Loc.Name(device.Name)));
    }

    // ---------- settings window API ----------

    public bool SetHotkey(string kind, string gesture)
    {
        switch (kind)
        {
            case "cycle": Settings.CycleHotkey = gesture; break;
            case "cycleBack": Settings.CycleBackHotkey = gesture; break;
            case "flyout": Settings.FlyoutHotkey = gesture; break;
            default: return false;
        }
        _store.Save();

        if (_hotkeys is null) return false;
        return kind switch
        {
            "cycle" => _hotkeys.Register(HotkeyCycleId, gesture, () => CycleForegroundApp(forward: true)),
            "cycleBack" => _hotkeys.Register(HotkeyCycleBackId, gesture, () => CycleForegroundApp(forward: false)),
            "flyout" => _hotkeys.Register(HotkeyFlyoutId, gesture, ToggleFlyout),
            _ => false,
        };
    }

    public bool SetDeviceHotkey(string deviceId, string gesture)
    {
        if (string.IsNullOrWhiteSpace(gesture))
            Settings.DeviceHotkeys.Remove(deviceId);
        else
            Settings.DeviceHotkeys[deviceId] = gesture;
        _store.Save();

        if (_hotkeys is null) return false;
        var id = GetOrCreateDeviceHotkeyId(deviceId);
        return _hotkeys.Register(id, gesture, () => SwitchForegroundAppToDevice(deviceId));
    }

    public void SetShowNotifications(bool enabled)
    {
        Settings.ShowNotifications = enabled;
        _store.Save();
    }

    public List<DeviceHotkeyRow> GetDeviceHotkeyRows()
    {
        var devices = _audio.GetDevices();
        return devices.Select((d, i) => new DeviceHotkeyRow(
            i + 1, d.Id, d.Name,
            Settings.DeviceHotkeys.TryGetValue(d.Id, out var g) ? g : "")).ToList();
    }

    // ---------- updates ----------

    /// <summary>Returns a status line for the Settings window.</summary>
    public async Task<string> CheckForUpdatesAsync(bool manual)
    {
        try
        {
            var update = await UpdateService.CheckAsync();
            _pendingUpdate = update;
            _flyoutVm.SetUpdate(update is null ? null : Loc.F("update.banner", update.Version.ToString(3)));
            if (update is null)
                return Loc.F("update.upToDate", UpdateService.CurrentVersion.ToString(3));

            if (!manual && _notifiedVersion != update.Version)
            {
                _notifiedVersion = update.Version;
                _tray?.ShowInfo(Loc.T("update.availableTitle"), Loc.F("update.availableText", update.Version.ToString(3)));
            }
            return Loc.F("update.banner", update.Version.ToString(3));
        }
        catch (Exception ex)
        {
            Log.Error("Update check", ex);
            return Loc.T("update.checkFailed");
        }
    }

    public async void InstallUpdate()
    {
        if (_pendingUpdate is null || _installing) return;
        _installing = true;
        _flyoutVm.IsUpdating = true;
        try
        {
            await UpdateService.InstallAsync(_pendingUpdate);
            _app.Shutdown(); // the new version is already starting and waits for us to exit
        }
        catch (Exception ex)
        {
            Log.Error("Update install", ex);
            _tray?.ShowWarning(Loc.T("update.availableTitle"), Loc.F("update.failed", ex.Message));
            _flyoutVm.IsUpdating = false;
            _installing = false;
        }
    }

    public void SetCheckForUpdates(bool enabled)
    {
        Settings.CheckForUpdates = enabled;
        _store.Save();
    }

    public void SetLanguage(string code)
    {
        Settings.Language = code;
        _store.Save();
        Loc.I.SetLanguage(code, userChoice: true);
    }

    private void OnLanguageChanged()
    {
        _tray?.UpdateTexts();
        UpdateHotkeyHint();
        if (_pendingUpdate != null) _flyoutVm.SetUpdate(Loc.F("update.banner", _pendingUpdate.Version.ToString(3)));
        if (_flyout?.IsVisible == true) RefreshFlyout();
    }

    private void UpdateHotkeyHint() =>
        _flyoutVm.HotkeyHint = string.IsNullOrWhiteSpace(Settings.CycleHotkey)
            ? ""
            : Loc.F("flyout.hotkeyHint", Settings.CycleHotkey);

    public void SetRemember(bool remember)
    {
        Settings.RememberChoices = remember;
        _store.Save();
    }

    public List<RuleRow> GetRuleRows()
    {
        var present = _audio.GetDevices().Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Settings.Rules
            .OrderBy(r => r.Value.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(r => new RuleRow(
                r.Key,
                Loc.Name(string.IsNullOrWhiteSpace(r.Value.DisplayName) ? r.Key : r.Value.DisplayName),
                $"({r.Key}.exe)",
                Loc.Name(string.IsNullOrWhiteSpace(r.Value.DeviceName) ? r.Value.DeviceId : r.Value.DeviceName),
                present.Contains(r.Value.DeviceId) ? "" : Loc.T("settings.notConnected")))
            .ToList();
    }

    public void RemoveRule(string key)
    {
        Settings.Rules.Remove(key);
        _rules.Forget(key);
        _store.Save();
        _audio.RouteApp(key, null);
    }

    public void ResetAll()
    {
        foreach (var key in Settings.Rules.Keys.ToList())
        {
            _audio.RouteApp(key, null);
            _rules.Forget(key);
        }
        Settings.Rules.Clear();
        _store.Save();
        try { AudioPolicyConfig.ClearAll(); }
        catch (Exception ex) { Log.Error("ClearAll", ex); }
    }

    // ---------- misc ----------

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General) return;
        _app.Dispatcher.BeginInvoke(() =>
        {
            ThemeService.Apply(_app.Resources);
            _tray?.UpdateTheme();
        });
    }

    public void Dispose()
    {
        _timer.Stop();
        _updateTimer.Stop();
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        Loc.I.LanguageChanged -= OnLanguageChanged;
        _hotkeys?.Dispose();
        _tray?.Dispose();
        _audio.Dispose();
    }
}
