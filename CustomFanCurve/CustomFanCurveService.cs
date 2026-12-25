using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.GodMode;
using LenovoLegionToolkit.Lib.Controllers.Sensors;
using LenovoLegionToolkit.Lib.Features;
using LenovoLegionToolkit.Lib.Listeners;
using LenovoLegionToolkit.Lib.Messaging;
using LenovoLegionToolkit.Lib.Messaging.Messages;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Plugin.CustomFanCurve
{
    internal class CustomFanCurveService : IDisposable
    {
        private readonly CustomFanCurveConfigManager _configManager;
        private readonly ICustomFanHardware _hardware;
        private readonly SensorProvider _sensorProvider;
        private readonly ICustomFanMonitoringService _monitoring;

        private readonly PowerModeFeature? _powerModeFeature;
        private readonly GodModeController? _godModeController;
        private readonly ITSModeFeature? _itsModeFeature;
        private readonly ITSModeFeature? _itsModeFeatureFallback;
        private readonly PowerModeListener? _powerModeListener;
        private readonly ThermalModeListener? _thermalModeListener;
        private readonly ITSModeListener? _itsModeListener;

        private volatile bool _disposed;
        private volatile bool _isEnabled;
        private volatile bool _isFullSpeed;
        private bool _isMaxPerformanceMode;
        private bool _powerModeFeatureBroken;
        private int _uiOpenCount;
        private int _internalSettingsDepth;
        private MachineInformation? _machineInfo;
        private int _activeSensorIntervalMs;

        private readonly ConcurrentDictionary<int, int> _lastAppliedRpm = new();
        private readonly ConcurrentDictionary<int, int> _lastCalcRpm = new();
        private readonly ConcurrentDictionary<int, long> _lastCalcTick = new();
        private readonly ConcurrentDictionary<int, long> _lastUiUpdateTicks = new();
        private readonly ConcurrentDictionary<int, double> _emaTemp = new();
        private readonly ConcurrentDictionary<int, long> _lastWriteTick = new();

        private readonly ConcurrentDictionary<int, float> _lastRawTemp = new();
        private readonly ConcurrentDictionary<int, long> _lastRawTempTick = new();
        
        private readonly TaskCompletionSource _initTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim _modeLock = new(1, 1);
        private readonly SemaphoreSlim _processLock = new(1, 1);

        public Task InitializationTask => _initTcs.Task;

        public event Action? StateChanged;

        public bool IsActive => _isEnabled || _isFullSpeed;

        public bool IsBlockedByPowerMode => _configManager.Settings.IsCustomFanEnabled && _hardware.IsSupported && !_isEnabled && !_isFullSpeed;

        public bool HasCustomPowerModeGate => SupportsCustomPowerMode();

        public CustomFanCurveService(CustomFanCurveConfigManager configManager, ICustomFanHardware hardware,
            SensorProvider sensorProvider, ICustomFanMonitoringService monitoring)
        {
            _configManager = configManager;
            _hardware = hardware;
            _hardware.ConfigManager = configManager;
            _sensorProvider = sensorProvider;
            _monitoring = monitoring;

            try
            {
                _powerModeFeature = IoCContainer.Resolve<PowerModeFeature>();
            }
            catch (Exception ex)
            {
                Logger.Debug($"PowerModeFeature resolve failed: {ex.GetType().Name}: {ex.Message}");
            }

            try
            {
                _godModeController = IoCContainer.Resolve<GodModeController>();
            }
            catch (Exception ex)
            {
                Logger.Debug($"GodModeController resolve failed: {ex.GetType().Name}: {ex.Message}");
            }

            if (_powerModeFeature != null)
            {
                Logger.Debug("Power mode detection: using PowerModeFeature + PowerModeListener/ThermalModeListener");
                try
                {
                    _powerModeListener = IoCContainer.Resolve<PowerModeListener>();
                }
                catch (Exception ex)
                {
                    Logger.Debug($"PowerModeListener resolve failed: {ex.GetType().Name}: {ex.Message}");
                }
                try
                {
                    _thermalModeListener = IoCContainer.Resolve<ThermalModeListener>();
                }
                catch (Exception ex)
                {
                    Logger.Debug($"ThermalModeListener resolve failed: {ex.GetType().Name}: {ex.Message}");
                }

                try
                {
                    _itsModeFeatureFallback = IoCContainer.Resolve<ITSModeFeature>();
                }
                catch (Exception ex)
                {
                    Logger.Debug($"ITSModeFeature fallback resolve failed: {ex.GetType().Name}: {ex.Message}");
                }
                try
                {
                    _itsModeListener = IoCContainer.Resolve<ITSModeListener>();
                }
                catch (Exception ex)
                {
                    Logger.Debug($"ITSModeListener resolve failed: {ex.GetType().Name}: {ex.Message}");
                }
                if (_itsModeFeatureFallback != null)
                    Logger.Debug("Power mode detection: ITSModeFeature also available as fallback");
            }
            else
            {
                try
                {
                    _itsModeFeature = IoCContainer.Resolve<ITSModeFeature>();
                }
                catch (Exception ex)
                {
                    Logger.Debug($"ITSModeFeature resolve failed: {ex.GetType().Name}: {ex.Message}");
                }
                try
                {
                    _itsModeListener = IoCContainer.Resolve<ITSModeListener>();
                }
                catch (Exception ex)
                {
                    Logger.Debug($"ITSModeListener resolve failed: {ex.GetType().Name}: {ex.Message}");
                }

                if (_itsModeFeature != null)
                    Logger.Debug("Power mode detection: using ITSModeFeature + ITSModeListener");
                else
                    Logger.Debug("Power mode detection: NEITHER PowerModeFeature nor ITSModeFeature available — plugin will only work if ApplyToAllPowerModes is enabled");
            }

            if (_powerModeListener != null)
                _powerModeListener.Changed += OnPowerModeChanged;
            if (_thermalModeListener != null)
                _thermalModeListener.Changed += OnThermalModeChanged;
            if (_itsModeListener != null)
                _itsModeListener.Changed += OnITSModeChanged;

            _configManager.SettingsChanged += () =>
            {
                if (_disposed || Volatile.Read(ref _internalSettingsDepth) > 0)
                {
                    return;
                }

                _ = HandleSettingsChangedAsync();
            };

            MessagingCenter.Subscribe<FanStateMessage>(this, m => 
            {
                if (m.State == FanState.Auto)
                    _ = DisableForAutoStateAsync();
                else if (_configManager.Settings.IsCustomFanEnabled)
                    _ = ReevaluateStateAsync();
            });
            _sensorProvider.SensorUpdated += OnSensorUpdated;
        }

        public async Task InitializeAsync()
        {
            try
            {
                try
                {
                    _machineInfo = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.Debug($"MachineInfo probe failed: {ex.GetType().Name}: {ex.Message}");
                }

                var settings = _configManager.Settings;
                if (settings.IsFullSpeed)
                {
                    UpdateInternalSetting(() => _configManager.UpdateSettings(static s => s.IsFullSpeed = false, "IsFullSpeed = False"));
                }

                _activeSensorIntervalMs = settings.SensorIntervalMs;

                await _modeLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_disposed) return;

                    var savedSnapshot = new Dictionary<int, int>(_configManager.Settings.FanMaxRpms);
                    await WithProcessLockAsync(() => _hardware.InitializeAsync(savedSnapshot)).ConfigureAwait(false);

                    var discovered = _hardware.GetDiscoveredMaxRpms();
                    if (discovered.Count > 0)
                    {
                        var merged = new Dictionary<int, int>(savedSnapshot);
                        bool changed = false;
                        foreach (var kv in discovered)
                        {
                            if (!merged.TryGetValue(kv.Key, out var existing) || existing != kv.Value)
                            {
                                merged[kv.Key] = kv.Value;
                                changed = true;
                            }
                        }

                        if (changed)
                        {
                            UpdateInternalSetting(() => _configManager.UpdateSettings(s => s.FanMaxRpms = merged, "FanMaxRpms updated"));
                        }
                    }

                    EnsureWriteRpmInHundredsInitializedCore();
                    if (_configManager.Settings.FanMaxRpms.Count > 0 && !_configManager.Settings.FallbackProbeDone)
                    {
                        UpdateInternalSetting(() => _configManager.UpdateSettings(static s => s.FallbackProbeDone = true, "FallbackProbeDone = True"));
                        Logger.Debug("Fallback probe completed and saved");
                    }

                    UpdateInternalSetting(() => _configManager.EnsureEntriesForFans(_hardware.AvailableFanIds));
                    await HandleModeChangeCoreAsync().ConfigureAwait(false);
                    if (_hardware.DidProbeFans && !_isEnabled && !_isFullSpeed)
                    {
                        await ReapplyGodModeIfActiveAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    _modeLock.Release();
                }

                StateChanged?.Invoke();
            }
            finally
            {
                _initTcs.TrySetResult();
            }
        }

        private void UpdateInternalSetting(Action update)
        {
            Interlocked.Increment(ref _internalSettingsDepth);
            try
            {
                update();
            }
            finally
            {
                Interlocked.Decrement(ref _internalSettingsDepth);
            }
        }

        internal bool DefaultWriteRpmInHundreds => _hardware.DefaultWriteRpmInHundreds;

        private void EnsureWriteRpmInHundredsInitializedCore()
        {
            var settings = _configManager.Settings;
            if (settings.IsWriteRpmInHundredsInitialized)
            {
                return;
            }

            bool applyDefault = _hardware.DefaultWriteRpmInHundreds && !settings.WriteRpmInHundreds;
            UpdateInternalSetting(() => _configManager.UpdateSettings(s =>
            {
                if (applyDefault)
                {
                    s.WriteRpmInHundreds = true;
                }

                s.IsWriteRpmInHundredsInitialized = true;
            }, applyDefault ? "WriteRpmInHundreds = True (auto-detected)" : "IsWriteRpmInHundredsInitialized = True"));
        }

        public void OnUIOpened()
        {
            _uiOpenCount++;
            StartSensorsIfNeeded();
        }

        public void OnUIClosed()
        {
            _uiOpenCount--;
            if (_uiOpenCount <= 0)
            {
                _uiOpenCount = 0;
                if (!_isEnabled && !_isFullSpeed)
                    StopSensorsIfNeeded();
            }
        }

        public async Task SetFullSpeed(bool isFullSpeed, bool updateSettings = true)
        {
            await _modeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await SetFullSpeedCoreAsync(isFullSpeed, updateSettings).ConfigureAwait(false);
            }
            finally
            {
                _modeLock.Release();
            }

            StateChanged?.Invoke();
        }

        private async Task SetFullSpeedCoreAsync(bool isFullSpeed, bool updateSettings)
        {
            if (_disposed) return;
            if (isFullSpeed && !_hardware.IsSupported) return;

            if (isFullSpeed)
            {
                _lastAppliedRpm.Clear();
                _lastWriteTick.Clear();
                _isFullSpeed = true;

                if (updateSettings)
                {
                    UpdateInternalSetting(() => _configManager.UpdateSettings(static s => s.IsFullSpeed = true, "IsFullSpeed = True"));
                }

                StartSensorsIfNeeded();
                await ForceRefreshAsync().ConfigureAwait(false);
            }
            else
            {
                _isFullSpeed = false;
                _lastAppliedRpm.Clear();
                _lastWriteTick.Clear();

                if (updateSettings)
                {
                    UpdateInternalSetting(() => _configManager.UpdateSettings(static s => s.IsFullSpeed = false, "IsFullSpeed = False"));
                }

                bool wasEnabled = _isEnabled;
                await HandleModeChangeCoreAsync().ConfigureAwait(false);
                if (!wasEnabled && !_isEnabled)
                {
                    await RestoreAutoFanAsync().ConfigureAwait(false);
                    if (_uiOpenCount <= 0)
                        StopSensorsIfNeeded();
                }
            }
        }

        public async Task SetCustomFanEnabled(bool enabled)
        {
            await _modeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed) return;

                UpdateInternalSetting(() => _configManager.UpdateSettings(s =>
                {
                    s.IsCustomFanEnabled = enabled;
                    if (!enabled && s.IsFullSpeed)
                    {
                        s.IsFullSpeed = false;
                    }
                }, $"IsCustomFanEnabled = {enabled}"));

                if (!enabled && _isFullSpeed)
                {
                    await SetFullSpeedCoreAsync(false, updateSettings: false).ConfigureAwait(false);
                }
                else
                {
                    await HandleModeChangeCoreAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                _modeLock.Release();
            }

            StateChanged?.Invoke();
        }

        private async Task DisableForAutoStateAsync()
        {
            await _modeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed) return;

                if (_configManager.Settings.IsFullSpeed)
                {
                    UpdateInternalSetting(() => _configManager.UpdateSettings(static s => s.IsFullSpeed = false, "IsFullSpeed = False"));
                }

                if (_isEnabled || _isFullSpeed)
                {
                    _isEnabled = false;
                    _isFullSpeed = false;
                    await RestoreAutoFanAsync().ConfigureAwait(false);
                    if (_uiOpenCount <= 0)
                    {
                        StopSensorsIfNeeded();
                    }
                }
            }
            finally
            {
                _modeLock.Release();
            }

            StateChanged?.Invoke();
        }

        private async Task SetEnabledAsync(bool enable)
        {
            await _modeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await SetEnabledCoreAsync(enable).ConfigureAwait(false);
            }
            finally
            {
                _modeLock.Release();
            }

            StateChanged?.Invoke();
        }

        private async Task SetEnabledCoreAsync(bool enable)
        {
            if (_disposed || _isEnabled == enable) return;

            _isEnabled = enable;
            Logger.Debug($"Fan control enabled={enable}");
            if (enable)
            {
                StartSensorsIfNeeded();
                if (_configManager.Settings.ForceRefreshOnEnable)
                    await ForceRefreshAsync().ConfigureAwait(false);
            }
            else
            {
                if (!_isFullSpeed)
                    await RestoreAutoFanAsync().ConfigureAwait(false);
                if (_uiOpenCount <= 0 && !_isFullSpeed)
                    StopSensorsIfNeeded();
            }
        }

        private Task RestoreAutoFanAsync()
            => WithProcessLockAsync(async () =>
            {
                try
                {
                    await _hardware.RestoreAutoAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.Debug($"Failed to restore auto fan: {ex.Message}");
                }

                await ReapplyGodModeIfActiveAsync().ConfigureAwait(false);
            });

        private async Task ReapplyGodModeIfActiveAsync()
        {
            if (_disposed || _godModeController == null || _powerModeFeature == null || _powerModeFeatureBroken || !SupportsCustomPowerMode())
            {
                return;
            }

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var state = await _powerModeFeature.GetStateAsync().WaitAsync(cts.Token).ConfigureAwait(false);
                if (state != PowerModeState.GodMode)
                {
                    return;
                }

                Logger.Debug("Re-applying GodMode fan table so firmware restores its fan table");
                await _godModeController.ApplyFanTableAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Debug($"Failed to re-apply GodMode state: {ex.Message}");
            }
        }

        private void StartSensorsIfNeeded()
        {
            if (!_sensorProvider.IsRunning)
            {
                _activeSensorIntervalMs = _configManager.Settings.SensorIntervalMs;
                _sensorProvider.Start(_activeSensorIntervalMs);
            }
        }

        private void StopSensorsIfNeeded()
        {
            if (_sensorProvider.IsRunning)
                _sensorProvider.Stop();
        }

        private async void OnSensorUpdated(HardwareSensorSnapshot snapshot)
        {
            if (_disposed)
                return;

            try
            {
                if (!_processLock.Wait(0))
                    return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            try
            {
                if (_disposed)
                    return;

                if (_uiOpenCount > 0 && !_isEnabled && !_isFullSpeed)
                    await UpdateMonitoringOnlyAsync(snapshot);

                if (_isEnabled || _isFullSpeed)
                    await Task.Run(() => ProcessAsync(snapshot));
            }
            catch (Exception ex)
            {
                Logger.Error("Sensor update cycle failed", ex);
            }
            finally
            {
                try
                {
                    _processLock.Release();
                }
                catch (ObjectDisposedException) { }
            }
        }

        private async Task ProcessAsync(HardwareSensorSnapshot snapshot)
        {
            if (!_isEnabled && !_isFullSpeed) return;

            var now = DateTime.UtcNow.Ticks;
            var cpuTemp = Math.Max(0, snapshot[SensorItem.CpuTemperature]);
            var gpuTemp = Math.Max(0, snapshot[SensorItem.GpuCoreTemperature]);

            if (_configManager.Settings.IgnoreZeroTemperature && cpuTemp <= 0 && gpuTemp <= 0)
            {
                Logger.Debug("Skipping cycle: both CPU and GPU temps are zero (sensor dropout)");
                return;
            }

            var fanSpeeds = await _sensorProvider.GetFanSpeedsAsync(_hardware.AvailableFanIds).ConfigureAwait(false);

            var results = new Dictionary<int, (bool ShouldWrite, int TargetRpm, int CurrentRpm, float Temp)>();
            var overrideResults = new Dictionary<int, (int TargetRpm, int CurrentRpm)>();

            var criticalTemp = _configManager.Settings.CriticalTemp;
            foreach (var entry in _configManager.GetAllEntries())
            {
                var temp = GetTemperatureForFan(entry, _hardware.AvailableFanIds, cpuTemp, gpuTemp);

                if (!_isFullSpeed && criticalTemp > 0 && Math.Max(cpuTemp, gpuTemp) >= criticalTemp)
                {
                    int currentRpm = await ProcessFullSpeed(entry, temp).ConfigureAwait(false);
                    overrideResults[entry.FanId] = (_hardware.GetMaxRpm(entry.FanId), currentRpm);
                    Logger.Debug($"Fan{entry.FanId}: CRITICAL TEMP override (maxTemp={Math.Max(cpuTemp, gpuTemp):F0} >= criticalTemp={criticalTemp})");
                    continue;
                }

                if (_isFullSpeed)
                {
                    int currentRpm = await ProcessFullSpeed(entry, temp).ConfigureAwait(false);
                    overrideResults[entry.FanId] = (_hardware.GetMaxRpm(entry.FanId), currentRpm);
                }
                else
                {
                    if (!fanSpeeds.TryGetValue(entry.FanId, out var currentRpm))
                    {
                        try { currentRpm = await _hardware.GetFanRpmAsync(entry.FanId).ConfigureAwait(false); }
                        catch { /* Ignore */ }
                    }
                    var res = await ProcessCurveMathAsync(entry, temp, snapshot, currentRpm, now);
                    results[entry.FanId] = (res.ShouldWrite, res.TargetRpm, currentRpm, temp);
                }
            }

            // Harmonic interference mitigation
            if (!_isFullSpeed && _configManager.Settings.EnableAcousticOffset && _hardware.AvailableFanIds.Count >= 2)
            {
                int fan0 = _hardware.AvailableFanIds[0];
                int fan1 = _hardware.AvailableFanIds[1];
                if (results.ContainsKey(fan0) && results.ContainsKey(fan1))
                {
                    var r0 = results[fan0];
                    var r1 = results[fan1];
                    if (r0.TargetRpm > 0 && r1.TargetRpm > 0 && Math.Abs(r0.TargetRpm - r1.TargetRpm) < _configManager.Settings.AcousticOffsetDeltaRpm)
                    {
                        int maxRpm1 = _hardware.GetMaxRpm(fan1);
                        int minRpm1 = _hardware.GetMinRpm(fan1);
                        int newTargetRpm1 = r1.TargetRpm + _configManager.Settings.AcousticOffsetAddRpm;
                        
                        if (newTargetRpm1 > maxRpm1) 
                        {
                            newTargetRpm1 = r1.TargetRpm - _configManager.Settings.AcousticOffsetAddRpm;
                        }

                        minRpm1 = Math.Min(minRpm1, maxRpm1);
                        newTargetRpm1 = Math.Clamp(newTargetRpm1, minRpm1, maxRpm1);

                        var decision = EvaluateWriteDecision(fan1, newTargetRpm1, r1.CurrentRpm, now);
                        results[fan1] = (decision.ShouldWrite, decision.TargetRpm, r1.CurrentRpm, r1.Temp);
                    }
                }
            }

            if (!_isFullSpeed && _configManager.Settings.SyncFanLevel && results.Count > 0)
            {
                double maxPercent = 0;
                foreach (var kv in results)
                {
                    int fanId = kv.Key;
                    int maxRpm = _hardware.GetMaxRpm(fanId);
                    if (maxRpm > 0)
                    {
                        double percent = (double)kv.Value.TargetRpm / maxRpm * 100.0;
                        if (percent > maxPercent) maxPercent = percent;
                    }
                }

                foreach (var fanId in results.Keys.ToList())
                {
                    var r = results[fanId];
                    int maxRpm = _hardware.GetMaxRpm(fanId);
                    int newTargetRpm = (int)Math.Round(maxPercent / 100.0 * maxRpm);
                    int minRpm = _hardware.GetMinRpm(fanId);
                    if (newTargetRpm > 0 && newTargetRpm < minRpm) newTargetRpm = minRpm;
                    newTargetRpm = Math.Clamp(newTargetRpm, 0, maxRpm);

                    if (newTargetRpm != r.TargetRpm)
                    {
                        Logger.Debug($"Fan{fanId}: SyncFanLevel override {r.TargetRpm} -> {newTargetRpm} RPM (maxPercent={maxPercent:F1}%)");
                        var decision = EvaluateWriteDecision(fanId, newTargetRpm, r.CurrentRpm, now);
                        results[fanId] = (decision.ShouldWrite, decision.TargetRpm, r.CurrentRpm, r.Temp);
                    }
                }
            }

            if (!_isFullSpeed)
            {
                foreach (var fanId in results.Keys.ToList())
                {
                    var r = results[fanId];
                    int finalRpm = r.CurrentRpm;

                    if (r.ShouldWrite)
                    {
                        _lastWriteTick[fanId] = now;
                        finalRpm = await WriteFanRpmAsync(fanId, r.TargetRpm, r.CurrentRpm);
                    }
                    else if (finalRpm == 0 && r.TargetRpm > 0 && _lastAppliedRpm.TryGetValue(fanId, out var lastApplied))
                    {
                        finalRpm = lastApplied;
                    }

                    results[fanId] = (r.ShouldWrite, r.TargetRpm, finalRpm, r.Temp);

                    TryUpdateMonitoring(fanId, r.Temp, finalRpm, r.TargetRpm, false);
                }
            }

            if (_configManager.Settings.IsSmartAutoEnabled)
            {
                var telemetry = FuzzyLogicFanController.GetGlobalTelemetry(snapshot);
                var telemetryFans = new Dictionary<int, (int TargetRpm, int CurrentRpm)>();
                foreach (var kv in results)
                    telemetryFans[kv.Key] = (kv.Value.TargetRpm, kv.Value.CurrentRpm);
                foreach (var kv in overrideResults)
                    telemetryFans[kv.Key] = kv.Value;

                var availIds = _hardware.AvailableFanIds;
                var outputStr = string.Join(" | ", telemetryFans.OrderBy(kv => kv.Key).Select(kv =>
                {
                    string fanName = FormatFanName(kv.Key, availIds);
                    return $"{fanName}: {kv.Value.CurrentRpm} RPM ({Resources.Resource.TargetSpeed}: {kv.Value.TargetRpm})";
                }));
                var decision = _isFullSpeed ? Resources.Resource.FullSpeedActive : telemetry.Decision;
                MessagingCenter.Publish(new SmartAutoTelemetryMessage(telemetry.ThermalLevel, telemetry.PowerLevel, telemetry.ThermalState, telemetry.PowerLoad, decision, outputStr));
            }
        }

        private static string FormatFanName(int fanId, IReadOnlyList<int> fanIds)
        {
            if (IsGpuFan(fanId, fanIds))
                return Resources.Resource.GpuFan;
            if (fanId is 4 or 5 || (fanIds.Count > 2 && fanId != fanIds[0]))
                return Resources.Resource.SystemFan;
            return Resources.Resource.CpuFan;
        }

        private static bool IsGpuFan(int fanId, IReadOnlyList<int> fanIds)
        {
            if (fanId == 2)
                return true;

            return fanIds.Count >= 2 && fanIds[0] == 0 && fanIds[1] == 1 && fanId == 1;
        }

        private static float GetTemperatureForFan(CustomFanCurveEntry entry, IReadOnlyList<int> fanIds, float cpuTemp, float gpuTemp)
        {
            if (entry.SensorSource == SensorSource.MaxCpuGpu) return Math.Max(cpuTemp, gpuTemp);
            if (entry.SensorSource == SensorSource.AverageCpuGpu) return (cpuTemp + gpuTemp) / 2.0f;

            return IsGpuFan(entry.FanId, fanIds) ? gpuTemp : cpuTemp;
        }

        private static bool IsSleepingGpuSensor(CustomFanCurveEntry entry, IReadOnlyList<int> fanIds, float temp)
        {
            return temp <= 0
                && entry.SensorSource == SensorSource.Default
                && IsGpuFan(entry.FanId, fanIds);
        }

        private async Task<int> ProcessFullSpeed(CustomFanCurveEntry entry, float temp)
        {
            var fanId = entry.FanId;
            var max = _hardware.GetMaxRpm(fanId);
            
            _lastWriteTick.TryGetValue(fanId, out var lastWrite);
            var hadLast = _lastAppliedRpm.TryGetValue(fanId, out var lastApplied);
            
            bool shouldWrite = !hadLast || lastApplied != max || (DateTime.UtcNow.Ticks - lastWrite) >= TimeSpan.FromSeconds(2.5).Ticks;

            if (shouldWrite)
            {
                await _hardware.SetFanRpmAsync(fanId, max).ConfigureAwait(false);
                _lastWriteTick[fanId] = DateTime.UtcNow.Ticks;
            }

            _lastAppliedRpm[fanId] = max;

            int currentRpm = 0;
            try
            {
                currentRpm = await _hardware.GetFanRpmAsync(fanId).ConfigureAwait(false);
            }
            catch { /* Ignore */ }

            TryUpdateMonitoring(fanId, temp, currentRpm, max, true);
            return currentRpm;
        }

        private (bool ShouldWrite, int TargetRpm) EvaluateWriteDecision(int fanId, int targetRpm, int currentRpm, long now)
        {
            var settings = _configManager.Settings;
            var hadLast = _lastAppliedRpm.TryGetValue(fanId, out var lastApplied);
            var isSteppingDown = hadLast && targetRpm < lastApplied;
            var delta = hadLast ? Math.Abs(lastApplied - targetRpm) : int.MaxValue;

            var minRpmChange = settings.EnableMinimumRpmChangeToApply ? settings.MinimumRpmChangeToApply : 0;
            var requiredDelta = isSteppingDown && settings.EnableStepDownGlide ? settings.StepDownSpamProtectionDelta : minRpmChange;
            var floorRpm = Math.Min(_hardware.GetMinRpm(fanId), _hardware.GetMaxRpm(fanId));
            var isSteppingToFloor = isSteppingDown && targetRpm <= floorRpm;
            var isSameOrClose = hadLast && !isSteppingToFloor && (delta < requiredDelta || targetRpm == lastApplied);
            if (isSameOrClose)
            {
                targetRpm = lastApplied;
            }

            _lastWriteTick.TryGetValue(fanId, out var lastWrite);
            bool isKeepAlive = (now - lastWrite) >= TimeSpan.FromSeconds(2.5).Ticks;
            bool isFanStuck = Math.Abs(currentRpm - targetRpm) > 500;

            var shouldWrite = !isSameOrClose
                || (settings.AlwaysWriteRpm && targetRpm > 0 && isKeepAlive)
                || (isFanStuck && targetRpm > 0 && isKeepAlive);

            Logger.Debug($"Fan{fanId}: shouldWrite={shouldWrite} targetRpm={targetRpm} currentRpm={currentRpm} lastApplied={lastApplied} delta={delta} requiredDelta={requiredDelta} isSteppingDown={isSteppingDown}");

            return (shouldWrite, targetRpm);
        }

        private Task<(bool ShouldWrite, int TargetRpm, int CurrentRpm)> ProcessCurveMathAsync(CustomFanCurveEntry entry, float temp, HardwareSensorSnapshot snapshot, int currentRpm, long now)
        {
            var fanId = entry.FanId;
            var settings = _configManager.Settings;
            var delayTicks = TimeSpan.FromMilliseconds(settings.CalculationDelayMs).Ticks;

            // Exponential Moving Average (EMA) Smoothing: Low-pass filter to ignore brief temperature fluctuations.
            double smoothedTemp = temp;
            if (settings.EnableEma)
            {
                double alpha = settings.EmaAlpha;
                smoothedTemp = _emaTemp.TryGetValue(fanId, out var lastEma)
                    ? (temp * alpha) + (lastEma * (1.0 - alpha))
                    : temp;
                _emaTemp[fanId] = smoothedTemp;
            }
            else
            {
                _emaTemp.TryRemove(fanId, out _);
            }
            
            float calcTemp = (float)smoothedTemp;

            // Derivative Spike Predictor: Forecasts thermal spikes using temperature rate-of-change (°C/s) to ramp fans early.
            if (settings.EnablePredictiveEngine && settings.DerivativeSpikeThreshold > 0)
            {
                _lastRawTempTick.TryGetValue(fanId, out var lastRawTick);
                _lastRawTemp.TryGetValue(fanId, out var lastRaw);
                if (lastRawTick > 0 && now > lastRawTick)
                {
                    double dtSeconds = (now - lastRawTick) / (double)TimeSpan.TicksPerSecond;
                    if (dtSeconds > 0)
                    {
                        double rateOfChange = (temp - lastRaw) / dtSeconds;

                        if (rateOfChange > settings.DerivativeSpikeThreshold)
                        {
                            float predictedTemp = (float)(temp + (rateOfChange * settings.DerivativeLookaheadSeconds));
                            float maxAllowed = Math.Max(temp, 100f);
                            float spikeTemp = Math.Clamp(predictedTemp, temp, maxAllowed);
                            calcTemp = Math.Max(calcTemp, spikeTemp);
                            Logger.Debug($"Fan{fanId}: DerivativePredictor fired rateOfChange={rateOfChange:F1}°C/s predicted={spikeTemp:F1}°C");
                        }
                    }
                }
                _lastRawTemp[fanId] = temp;
                _lastRawTempTick[fanId] = now;
            }

            _lastCalcTick.TryGetValue(fanId, out var lastTick);
            _lastCalcRpm.TryGetValue(fanId, out var cachedRpm);

            var needRecalc = !_lastCalcTick.ContainsKey(fanId) || now - lastTick >= delayTicks;

            int targetRpm;
            if (needRecalc)
            {
                int idealRpm;
                float evalTemp = calcTemp;
                var availIds = _hardware.AvailableFanIds;
                if (settings.IsSmartAutoEnabled)
                {
                    bool isGpuFan = IsGpuFan(fanId, availIds);
                    bool isSystemFan = fanId is 4 or 5 || (!isGpuFan && availIds.Count > 2 && fanId != availIds[0]);
                    idealRpm = FuzzyLogicFanController.CalculateSmartRpm(snapshot, evalTemp, _hardware.GetMaxRpm(fanId), isGpuFan, isSystemFan);
                }
                else
                {
                    // Hysteresis Deadzone: Artificially pads temperature when the fan is spinning to prevent rapid on/off pulsing.
                    if (settings.EnableHysteresis && settings.HysteresisDeadzoneTemp > 0 && cachedRpm > 0)
                    {
                        evalTemp += settings.HysteresisDeadzoneTemp;
                    }

                    var r = CustomFanCurveCalculator.Calculate(entry, evalTemp, _hardware.GetMaxRpm(fanId));
                    if (!r.HasValue) return Task.FromResult((false, cachedRpm, 0));
                    idealRpm = Math.Min(r.Value, _hardware.GetMaxRpm(fanId));
                }

                
                float hardwareMax = Math.Max(snapshot[SensorItem.CpuTemperature], snapshot[SensorItem.GpuCoreTemperature]);
                float safetyEvalTemp = Math.Max(calcTemp, hardwareMax);
                int safeMinPercent = CustomFanCurveCalculator.GetSafeMinPercent(safetyEvalTemp);
                
                int safeMinRpm = (int)Math.Round(safeMinPercent / 100.0 * _hardware.GetMaxRpm(fanId));
                idealRpm = Math.Max(idealRpm, safeMinRpm);

                int stepRpm = _hardware.GetRpmStep(fanId);
                int ceilingRpm = _hardware.GetMaxRpm(fanId);
                int floorRpm = Math.Min(_hardware.GetMinRpm(fanId), ceilingRpm);
                if (IsSleepingGpuSensor(entry, availIds, temp))
                {
                    idealRpm = Math.Max(floorRpm, safeMinRpm);
                }

                if (idealRpm > 0)
                {
                    if (stepRpm > 1)
                    {
                        idealRpm = (int)Math.Round(idealRpm / (double)stepRpm) * stepRpm;
                    }

                    idealRpm = Math.Clamp(idealRpm, floorRpm, ceilingRpm);
                }

                // Asymmetric Step-Down: Smooths fan deceleration to prevent bearing wear and audible chopping.
                int lastCalcRpm = _lastCalcRpm.TryGetValue(fanId, out int value) ? value : idealRpm;
                targetRpm = idealRpm;

                if (settings.EnableStepDownGlide && settings.StepDownRateRpmPerSec > 0 && idealRpm < lastCalcRpm)
                {
                    double rawDt = (now - lastTick) / (double)TimeSpan.TicksPerSecond;
                    double dtSeconds = Math.Min(rawDt, 2.0);
                    int maxDrop = (int)(settings.StepDownRateRpmPerSec * dtSeconds);
                    targetRpm = Math.Max(idealRpm, lastCalcRpm - maxDrop);
                    Logger.Debug($"Fan{fanId}: stepDown ideal={idealRpm} current={lastCalcRpm} maxDrop={maxDrop} dtSec={dtSeconds:F4} -> target={targetRpm}");
                }

                if (targetRpm > 0 && targetRpm < floorRpm)
                {
                    targetRpm = 0;
                }

                _lastCalcRpm[fanId] = targetRpm;
                _lastCalcTick[fanId] = now;

                Logger.Debug($"Fan{fanId}: recalc idealRpm={idealRpm} cachedRpm={cachedRpm} -> targetRpm={targetRpm} evalTemp={evalTemp:F1}");
            }
            else
            {
                targetRpm = cachedRpm;
            }

            if (targetRpm <= 0 && currentRpm > 0)
            {
                if (_lastCalcRpm.TryGetValue(fanId, out int lc) && lc == 0)
                {
                    targetRpm = 0;
                }
                else
                {
                    int baseRpm = lc > 0 ? lc : currentRpm;
                    int minRpm = _hardware.GetMinRpm(fanId);

                    if (baseRpm <= minRpm)
                    {
                        targetRpm = 0;
                    }
                    else if (baseRpm - 100 <= minRpm)
                    {
                        targetRpm = minRpm;
                    }
                    else
                    {
                        targetRpm = baseRpm - 100;
                    }
                }

                _lastCalcRpm[fanId] = targetRpm;
                Logger.Debug($"Fan{fanId}: softLanding targetRpm={targetRpm} currentRpm={currentRpm}");
            }

            var decision = EvaluateWriteDecision(fanId, targetRpm, currentRpm, now);
            return Task.FromResult((decision.ShouldWrite, decision.TargetRpm, currentRpm));
        }

        private async Task<int> WriteFanRpmAsync(int fanId, int targetRpm, int currentRpm)
        {
            var settings = _configManager.Settings;

            try
            {
                if (settings.SpinUpBoostEnabled && targetRpm > 0 && currentRpm <= 0 && targetRpm < settings.SpinUpBoostRpm)
                {
                    await _hardware.SetFanRpmAsync(fanId, settings.SpinUpBoostRpm).ConfigureAwait(false);
                    await Task.Delay(settings.SpinUpBoostDurationMs).ConfigureAwait(false);
                }

                await _hardware.SetFanRpmAsync(fanId, targetRpm).ConfigureAwait(false);
                _lastAppliedRpm[fanId] = targetRpm;
                
                try
                {
                    return await _hardware.GetFanRpmAsync(fanId).ConfigureAwait(false);
                }
                catch
                {
                    return targetRpm;
                }
            }
            catch (Exception ex)
            {
                if (ex is OperationCanceledException || ex is TimeoutException)
                    Logger.Debug($"Fan{fanId}: write timed out");
                else
                    Logger.Debug($"Fan{fanId}: write failed: {ex.Message}");
                    
                return currentRpm;
            }
        }

        private void TryUpdateMonitoring(int fanId, float temp, int rpm, int targetRpm, bool force)
        {
            var interval = TimeSpan.FromMilliseconds(_configManager.Settings.UiUpdateIntervalMs).Ticks;
            var now = DateTime.UtcNow.Ticks;
            if (force || now - _lastUiUpdateTicks.GetValueOrDefault(fanId) >= interval)
            {
                _monitoring.Update(fanId, temp, rpm, targetRpm, 0, _hardware.GetMinRpm(fanId), _hardware.GetMaxRpm(fanId), _hardware.GetRpmStep(fanId));
                _lastUiUpdateTicks[fanId] = now;
            }
        }

        private async Task UpdateMonitoringOnlyAsync(HardwareSensorSnapshot snapshot)
        {
            var cpuTemp = Math.Max(0, snapshot[SensorItem.CpuTemperature]);
            var gpuTemp = Math.Max(0, snapshot[SensorItem.GpuCoreTemperature]);

            var availIds = _hardware.AvailableFanIds;
            var liveRpms = new Dictionary<int, int>();
            foreach (var fanId in availIds)
            {
                var entry = _configManager.GetEntry(fanId) ?? new CustomFanCurveEntry { FanId = fanId };
                var temp = GetTemperatureForFan(entry, availIds, cpuTemp, gpuTemp);
                var rpm = 0;
                try
                {
                    rpm = await _hardware.GetFanRpmAsync(fanId).ConfigureAwait(false);
                }
                catch { /* Ignore */ }

                liveRpms[fanId] = rpm;
                _monitoring.Update(fanId, temp, rpm, _lastAppliedRpm.TryGetValue(fanId, out var tr) ? tr : 0, 0, _hardware.GetMinRpm(fanId), _hardware.GetMaxRpm(fanId), _hardware.GetRpmStep(fanId));
            }

            if (_configManager.Settings.IsSmartAutoEnabled)
            {
                var telemetry = FuzzyLogicFanController.GetGlobalTelemetry(snapshot);
                string decision;
                if (!_hardware.IsSupported)
                    decision = Resources.Resource.SmartAutoHardwareNotSupported;
                else if (!_configManager.Settings.IsCustomFanEnabled)
                    decision = Resources.Resource.SmartAutoDisabled;
                else
                    decision = Resources.Resource.SmartAutoInactiveRequiresCustom;

                var outputStr = liveRpms.Count > 0
                    ? string.Join(" | ", liveRpms.OrderBy(kv => kv.Key).Select(kv => $"{FormatFanName(kv.Key, availIds)}: {kv.Value} RPM"))
                    : "-";
                MessagingCenter.Publish(new SmartAutoTelemetryMessage(telemetry.ThermalLevel, telemetry.PowerLevel, telemetry.ThermalState, telemetry.PowerLoad, decision, outputStr));
            }
        }

        private async void OnPowerModeChanged(object? s, PowerModeListener.ChangedEventArgs e)
        {
            try
            {
                await HandleModeChangeAsync();
            }
            catch (Exception ex)
            {
                Logger.Error("Power mode change handling failed", ex);
            }
        }

        private async void OnThermalModeChanged(object? s, ThermalModeListener.ChangedEventArgs e)
        {
            try
            {
                await HandleModeChangeAsync();
            }
            catch (Exception ex)
            {
                Logger.Error("Thermal mode change handling failed", ex);
            }
        }

        private async void OnITSModeChanged(object? s, ITSModeListener.ChangedEventArgs e)
        {
            try
            {
                await HandleModeChangeAsync();
            }
            catch (Exception ex)
            {
                Logger.Error("ITS mode change handling failed", ex);
            }
        }

        private async Task HandleSettingsChangedAsync()
        {
            await _modeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed) return;

                var settings = _configManager.Settings;
                if (settings.SensorIntervalMs != _activeSensorIntervalMs)
                {
                    _activeSensorIntervalMs = settings.SensorIntervalMs;
                    if (_sensorProvider.IsRunning)
                    {
                        _sensorProvider.Stop();
                        _sensorProvider.Start(_activeSensorIntervalMs);
                    }
                }

                if (settings.IsFullSpeed != _isFullSpeed)
                {
                    var enablingFullSpeed = settings.IsFullSpeed;
                    await SetFullSpeedCoreAsync(enablingFullSpeed, updateSettings: false).ConfigureAwait(false);
                    if (enablingFullSpeed)
                    {
                        await HandleModeChangeCoreAsync().ConfigureAwait(false);
                    }
                }
                else
                {
                    await HandleModeChangeCoreAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("Handling settings change failed", ex);
            }
            finally
            {
                _modeLock.Release();
            }

            StateChanged?.Invoke();
        }

        private async Task HandleModeChangeAsync()
        {
            await _modeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed) return;
                await HandleModeChangeCoreAsync().ConfigureAwait(false);
            }
            finally
            {
                _modeLock.Release();
            }

            StateChanged?.Invoke();
        }

        private async Task HandleModeChangeCoreAsync()
        {
            if (_disposed) return;

            var settings = _configManager.Settings;
            _isMaxPerformanceMode = await CheckIsMaxPerformanceModeAsync().ConfigureAwait(false);

            var user = settings.IsCustomFanEnabled;
            var requiresPowerModeGate = SupportsCustomPowerMode();
            var shouldEnable = user && _hardware.IsSupported
                && (!requiresPowerModeGate || _isMaxPerformanceMode || settings.ApplyToAllPowerModes);
            if (shouldEnable != _isEnabled)
                Logger.Debug($"HandleModeChange: userEnabled={user} hwSupported={_hardware.IsSupported} powerGate={requiresPowerModeGate} isMaxPerf={_isMaxPerformanceMode} applyToAll={settings.ApplyToAllPowerModes} -> shouldEnable={shouldEnable}");

            await SetEnabledCoreAsync(shouldEnable).ConfigureAwait(false);

            if (settings.ForceRefreshOnModeSwitch && (shouldEnable || _isFullSpeed))
            {
                for (var i = 0; i < settings.ModeSwitchRefreshCount; i++)
                {
                    await ForceRefreshAsync().ConfigureAwait(false);
                    if (i < settings.ModeSwitchRefreshCount - 1)
                        await Task.Delay(settings.ModeSwitchRefreshDelayMs).ConfigureAwait(false);
                }
            }
            else if (settings.ClearCachedStateWhenLeavingCustomMode && !shouldEnable && !_isFullSpeed)
            {
                _lastAppliedRpm.Clear();
                _lastCalcRpm.Clear();
                _lastCalcTick.Clear();
                _lastWriteTick.Clear();
                _emaTemp.Clear();
                _lastRawTemp.Clear();
                _lastRawTempTick.Clear();
            }
        }

        private bool SupportsCustomPowerMode()
        {
            if (_machineInfo is not { } mi)
            {
                return (_powerModeFeature != null && !_powerModeFeatureBroken)
                    || (_itsModeFeature ?? _itsModeFeatureFallback) != null;
            }

            bool hasGodMode = _powerModeFeature != null && !_powerModeFeatureBroken
                && (mi.Properties.SupportsGodMode || mi.SupportedPowerModes.Contains(PowerModeState.GodMode));
            bool hasItsGeek = (_itsModeFeature ?? _itsModeFeatureFallback) != null && mi.Properties.SupportsITSMode;
            return hasGodMode || hasItsGeek;
        }

        private async Task<bool> CheckIsMaxPerformanceModeAsync()
        {
            var isItsDevice = _machineInfo?.Properties.SupportsITSMode == true;

            if (!isItsDevice && _powerModeFeature != null && !_powerModeFeatureBroken)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    var state = await _powerModeFeature.GetStateAsync()
                        .WaitAsync(cts.Token).ConfigureAwait(false);
                    var isMax = state == PowerModeState.GodMode;
                    Logger.Debug($"CheckMaxPerf: PowerModeFeature state={state} isMaxPerf={isMax}");
                    return isMax;
                }
                catch (Exception ex)
                {
                    if (ex is not OperationCanceledException && ex is not TimeoutException)
                        _powerModeFeatureBroken = true;
                    
                    Logger.Debug($"CheckMaxPerf: PowerModeFeature WMI not available ({ex.GetType().Name}), using ITS fallback");
                }
            }

            var itsFeature = _itsModeFeature ?? _itsModeFeatureFallback;
            if (itsFeature != null)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    var state = await itsFeature.GetStateAsync()
                        .WaitAsync(cts.Token).ConfigureAwait(false);
                    var isMax = state == ITSMode.MmcGeek;
                    if (isMax != _isMaxPerformanceMode)
                        Logger.Debug($"CheckMaxPerf: ITS state={state} isMaxPerf={isMax}");
                    return isMax;
                }
                catch { }
            }

            Logger.Debug("CheckMaxPerf: no power mode feature available, returning false");
            return false;
        }

        private Task ForceRefreshAsync()
            => WithProcessLockAsync(async () =>
            {
                await ProcessAsync(_sensorProvider.LatestSnapshot ?? new HardwareSensorSnapshot()).ConfigureAwait(false);
            });

        private async Task WithProcessLockAsync(Func<Task> action)
        {
            if (_disposed) return;

            try
            {
                await _processLock.WaitAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            try
            {
                if (_disposed) return;
                await action().ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    _processLock.Release();
                }
                catch (ObjectDisposedException) { }
            }
        }

        private async Task ReevaluateStateAsync()
        {
            await HandleModeChangeAsync();
        }

        public async Task TeardownAsync()
        {
            if (_disposed) return;

            bool acquired = false;
            try
            {
                await _modeLock.WaitAsync().ConfigureAwait(false);
                acquired = true;
                if (_disposed) return;

                if (_isEnabled || _isFullSpeed)
                {
                    _isEnabled = false;
                    _isFullSpeed = false;
                    await RestoreAutoFanAsync().ConfigureAwait(false);
                }
            }
            catch (ObjectDisposedException) { }
            finally
            {
                if (acquired)
                {
                    try { _modeLock.Release(); }
                    catch (ObjectDisposedException) { }
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;

            _disposed = true;
            _sensorProvider.SensorUpdated -= OnSensorUpdated;
            if (_powerModeListener != null)
                _powerModeListener.Changed -= OnPowerModeChanged;
            if (_thermalModeListener != null)
                _thermalModeListener.Changed -= OnThermalModeChanged;
            if (_itsModeListener != null)
                _itsModeListener.Changed -= OnITSModeChanged;

            MessagingCenter.Unsubscribe(this);
            StopSensorsIfNeeded();
            _modeLock.Dispose();
            _processLock.Dispose();
        }
    }
}
