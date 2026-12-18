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
        private readonly ConcurrentDictionary<int, int> _lastIdealRpm = new();
        private readonly ConcurrentDictionary<int, long> _lastWriteTick = new();

        private readonly ConcurrentDictionary<int, float> _lastRawTemp = new();
        private readonly ConcurrentDictionary<int, long> _lastRawTempTick = new();
        
        private readonly TaskCompletionSource _initTcs = new();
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
                    _ = SetEnabledAsync(false);
                else if (_configManager.Settings.IsCustomFanEnabled)
                    _ = SetEnabledAsync(true);
            });
            _sensorProvider.SensorUpdated += OnSensorUpdated;
        }

        public async Task InitializeAsync()
        {
            try
            {
                Logger.Debug("Service initialization starting...");
                _machineInfo = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);
                var settings = _configManager.Settings;
                _activeSensorIntervalMs = settings.SensorIntervalMs;
                var saved = settings.FanMaxRpms;
                await _hardware.InitializeAsync(saved).ConfigureAwait(false);
                Logger.Debug($"Hardware initialization complete: IsSupported={_hardware.IsSupported}, DefaultWriteRpmInHundreds={_hardware.DefaultWriteRpmInHundreds}, AvailableFanIds=[{string.Join(", ", _hardware.AvailableFanIds)}]");
                EnsureWriteRpmInHundredsInitializedCore();
                if (saved.Count > 0 && !_configManager.Settings.FallbackProbeDone)
                {
                    UpdateInternalSetting(() => _configManager.UpdateSettings(static s => s.FallbackProbeDone = true, "FallbackProbeDone = True"));
                    Logger.Debug("Fallback probe completed and saved");
                }

                UpdateInternalSetting(() => _configManager.EnsureEntriesForFans(_hardware.AvailableFanIds));
                Logger.Debug($"Fan entries ensured for {_hardware.AvailableFanIds.Count} fan(s)");
                await ReevaluateStateAsync();
                if (_hardware.DidProbeFans && !_isEnabled && !_isFullSpeed)
                {
                    await ReapplyGodModeIfActiveAsync().ConfigureAwait(false);
                }
                Logger.Debug("Service initialization complete");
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
            UpdateInternalSetting(() => _configManager.UpdateSettings(s => s.IsCustomFanEnabled = enabled, $"IsCustomFanEnabled = {enabled}"));
            await ReevaluateStateAsync();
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

            var cpuTemp = Math.Max(0, snapshot[SensorItem.CpuTemperature]);
            var gpuTemp = Math.Max(0, snapshot[SensorItem.GpuCoreTemperature]);

            if (_configManager.Settings.IgnoreZeroTemperature && cpuTemp <= 0 && gpuTemp <= 0)
            {
                Logger.Debug("Skipping cycle: both CPU and GPU temps are zero (sensor dropout)");
                return;
            }

            var fanSpeeds = await _sensorProvider.GetFanSpeedsAsync(_hardware.AvailableFanIds).ConfigureAwait(false);

            var results = new Dictionary<int, (bool ShouldWrite, int TargetRpm, int CurrentRpm, float Temp)>();

            var criticalTemp = _configManager.Settings.CriticalTemp;
            foreach (var entry in _configManager.GetAllEntries())
            {
                var temp = GetTemperatureForFan(entry, _hardware.AvailableFanIds, cpuTemp, gpuTemp);

                if (!_isFullSpeed && criticalTemp > 0 && Math.Max(cpuTemp, gpuTemp) >= criticalTemp)
                {
                    await ProcessFullSpeed(entry, temp).ConfigureAwait(false);
                    Logger.Debug($"Fan{entry.FanId}: CRITICAL TEMP override (maxTemp={Math.Max(cpuTemp, gpuTemp):F0} >= criticalTemp={criticalTemp})");
                    continue;
                }

                if (_isFullSpeed)
                {
                    await ProcessFullSpeed(entry, temp).ConfigureAwait(false);
                }
                else
                {
                    if (!fanSpeeds.TryGetValue(entry.FanId, out var currentRpm))
                    {
                        try { currentRpm = await _hardware.GetFanRpmAsync(entry.FanId).ConfigureAwait(false); }
                        catch { /* Ignore */ }
                    }
                    var res = await ProcessCurveMathAsync(entry, temp, snapshot, currentRpm);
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
                        
                        var hadLast = _lastAppliedRpm.TryGetValue(fan1, out var lastApplied);
                        var delta = hadLast ? Math.Abs(lastApplied - newTargetRpm1) : int.MaxValue;
                        bool isSteppingDown = _lastIdealRpm.TryGetValue(fan1, out var ideal) && _lastCalcRpm.TryGetValue(fan1, out var calc) && ideal < calc;
                        var minRpmChange = _configManager.Settings.EnableMinimumRpmChangeToApply ? _configManager.Settings.MinimumRpmChangeToApply : 0;
                        var requiredDelta = isSteppingDown ? _configManager.Settings.StepDownSpamProtectionDelta : minRpmChange;
                        
                        var isSameOrClose = hadLast && (delta < requiredDelta || newTargetRpm1 == lastApplied);
                        if (isSameOrClose)
                        {
                            newTargetRpm1 = lastApplied;
                        }

                        _lastWriteTick.TryGetValue(fan1, out var lastWrite);
                        bool isKeepAlive = (DateTime.UtcNow.Ticks - lastWrite) >= TimeSpan.FromSeconds(2.5).Ticks;

                        bool isFanStuck = Math.Abs(r1.CurrentRpm - newTargetRpm1) > 500;

                        bool shouldWrite = _configManager.Settings.EnableMaxFanWriteEachCycle
                            || (!isSameOrClose)
                            || (_configManager.Settings.ForceWriteWhenRpmZero && newTargetRpm1 == 0 && isKeepAlive)
                            || (_configManager.Settings.AlwaysWriteRpm && newTargetRpm1 > 0 && isKeepAlive)
                            || (isFanStuck && newTargetRpm1 > 0 && isKeepAlive);

                        if (shouldWrite) _lastWriteTick[fan1] = DateTime.UtcNow.Ticks;

                        results[fan1] = (shouldWrite, newTargetRpm1, r1.CurrentRpm, r1.Temp);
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
                    var (ShouldWrite, TargetRpm, CurrentRpm, Temp) = results[fanId];
                    int maxRpm = _hardware.GetMaxRpm(fanId);
                    int newTargetRpm = (int)Math.Round(maxPercent / 100.0 * maxRpm);
                    int minRpm = _hardware.GetMinRpm(fanId);
                    if (newTargetRpm > 0 && newTargetRpm < minRpm) newTargetRpm = minRpm;
                    newTargetRpm = Math.Clamp(newTargetRpm, 0, maxRpm);

                    if (newTargetRpm != TargetRpm)
                    {
                        Logger.Debug($"Fan{fanId}: SyncFanLevel override {TargetRpm} -> {newTargetRpm} RPM (maxPercent={maxPercent:F1}%)");
                        results[fanId] = (true, newTargetRpm, CurrentRpm, Temp);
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

            if (_configManager.Settings.IsSmartAutoEnabled && !_isFullSpeed)
            {
                var telemetry = FuzzyLogicFanController.GetGlobalTelemetryStrings(snapshot);
                var outputStr = string.Join(" | ", results.OrderBy(kv => kv.Key).Select(kv => 
                {
                    string fanName = kv.Key switch { 2 => "GPU Fan", 4 or 5 => "System Fan", 1 => "CPU Fan", _ => $"Fan {kv.Key}" };
                    return $"{fanName}: {kv.Value.CurrentRpm} RPM (Target: {kv.Value.TargetRpm})";
                }));
                MessagingCenter.Publish(new SmartAutoTelemetryMessage(telemetry.ThermalState, telemetry.PowerLoad, telemetry.Decision, outputStr));
            }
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

        private async Task ProcessFullSpeed(CustomFanCurveEntry entry, float temp)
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
        }

        private async Task<(bool ShouldWrite, int TargetRpm, int CurrentRpm)> ProcessCurveMathAsync(CustomFanCurveEntry entry, float temp, HardwareSensorSnapshot snapshot, int currentRpm)
        {
            var fanId = entry.FanId;
            var settings = _configManager.Settings;
            var now = DateTime.UtcNow.Ticks;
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
                            float maxAllowed = Math.Max(temp, (float)settings.SafeMaxTemp);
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

            bool isSteppingDown = _lastIdealRpm.ContainsKey(fanId) && _lastCalcRpm.ContainsKey(fanId) && _lastIdealRpm[fanId] < _lastCalcRpm[fanId];

            var needRecalc = !_lastCalcTick.ContainsKey(fanId) || now - lastTick >= delayTicks;

            int targetRpm;
            if (needRecalc)
            {
                int idealRpm;
                float evalTemp = calcTemp;
                if (settings.IsSmartAutoEnabled)
                {
                    var availIds = _hardware.AvailableFanIds;
                    int fanIndex = 0;
                    for (int fi = 0; fi < availIds.Count; fi++) { if (availIds[fi] == fanId) { fanIndex = fi; break; } }
                    idealRpm = FuzzyLogicFanController.CalculateSmartRpm(snapshot, evalTemp, _hardware.GetMaxRpm(fanId), cachedRpm, fanIndex);
                }
                else
                {
                    // Hysteresis Deadzone: Artificially pads temperature when the fan is spinning to prevent rapid on/off pulsing.
                    if (settings.EnableHysteresis && settings.HysteresisDeadzoneTemp > 0 && cachedRpm > 0)
                    {
                        evalTemp += settings.HysteresisDeadzoneTemp;
                    }

                    var r = CustomFanCurveCalculator.Calculate(entry, evalTemp, _hardware.GetMaxRpm(fanId));
                    if (!r.HasValue) return (false, cachedRpm, 0);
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
                if (floorRpm > 0 && IsSleepingGpuSensor(entry, _hardware.AvailableFanIds, temp))
                {
                    idealRpm = Math.Max(idealRpm, floorRpm);
                }

                if (idealRpm > 0)
                {
                    if (stepRpm > 1)
                    {
                        idealRpm = (int)Math.Round(idealRpm / (double)stepRpm) * stepRpm;
                    }

                    idealRpm = Math.Clamp(idealRpm, floorRpm, ceilingRpm);
                }

                Logger.Debug($"Fan{fanId}: normalized ideal={idealRpm} floor={floorRpm} ceiling={ceilingRpm} step={stepRpm}");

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

                int minRpm = _hardware.GetMinRpm(fanId);
                if (targetRpm > 0 && targetRpm < minRpm)
                {
                    targetRpm = 0;
                }

                _lastIdealRpm[fanId] = idealRpm;
                _lastCalcRpm[fanId] = targetRpm;
                _lastCalcTick[fanId] = now;

                Logger.Debug($"Fan{fanId}: recalc idealRpm={idealRpm} cachedRpm={cachedRpm} -> targetRpm={targetRpm} evalTemp={evalTemp:F1} isSteppingDown={isSteppingDown}");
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

            var hadLast = _lastAppliedRpm.TryGetValue(fanId, out var lastApplied);
            var delta = hadLast ? Math.Abs(lastApplied - targetRpm) : int.MaxValue;

            var minRpmChange = settings.EnableMinimumRpmChangeToApply ? settings.MinimumRpmChangeToApply : 0;
            var requiredDelta = isSteppingDown ? settings.StepDownSpamProtectionDelta : minRpmChange;
            var isSameOrClose = hadLast && (delta < requiredDelta || targetRpm == lastApplied);
            if (isSameOrClose)
            {
                targetRpm = lastApplied;
            }

            var isSteppingToZero = isSteppingDown && targetRpm <= 0;

            _lastWriteTick.TryGetValue(fanId, out var lastWrite);
            bool isKeepAlive = (now - lastWrite) >= TimeSpan.FromSeconds(2.5).Ticks;

            bool isFanStuck = Math.Abs(currentRpm - targetRpm) > 500;

            var shouldWrite = settings.EnableMaxFanWriteEachCycle
                || !isSameOrClose
                || isSteppingToZero
                || (settings.ForceWriteWhenRpmZero && targetRpm == 0 && isKeepAlive)
                || (settings.AlwaysWriteRpm && targetRpm > 0 && isKeepAlive)
                || (isFanStuck && targetRpm > 0 && isKeepAlive);

            if (shouldWrite) _lastWriteTick[fanId] = now;

            Logger.Debug($"Fan{fanId}: shouldWrite={shouldWrite} targetRpm={targetRpm} currentRpm={currentRpm} lastApplied={lastApplied} delta={delta} requiredDelta={requiredDelta} isSteppingDown={isSteppingDown}");

            return (shouldWrite, targetRpm, currentRpm);
        }

        private async Task<int> WriteFanRpmAsync(int fanId, int targetRpm, int currentRpm)
        {
            var settings = _configManager.Settings;

            try
            {
                var hasLastApplied = _lastAppliedRpm.TryGetValue(fanId, out var lastAppliedVal);
                var isPreviouslyStopped = !hasLastApplied || lastAppliedVal == 0;
                if (settings.SpinUpBoostEnabled && targetRpm > 0 && isPreviouslyStopped && targetRpm < settings.SpinUpBoostRpm)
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
                    Logger.Debug($"Timeout writing fan RPM for fan {fanId}. EC is unresponsive in this power mode.");
                else
                    Logger.Debug($"Failed to write fan RPM for fan {fanId}: {ex.Message}");
                    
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

            foreach (var fanId in _hardware.AvailableFanIds)
            {
                var entry = _configManager.GetEntry(fanId) ?? new CustomFanCurveEntry { FanId = fanId };
                var temp = GetTemperatureForFan(entry, _hardware.AvailableFanIds, cpuTemp, gpuTemp);
                var rpm = 0;
                try
                {
                    rpm = await _hardware.GetFanRpmAsync(fanId).ConfigureAwait(false);
                }
                catch { /* Ignore */ }

                _monitoring.Update(fanId, temp, rpm, _lastAppliedRpm.TryGetValue(fanId, out var tr) ? tr : 0, 0, _hardware.GetMinRpm(fanId), _hardware.GetMaxRpm(fanId), _hardware.GetRpmStep(fanId));
            }

            if (_configManager.Settings.IsSmartAutoEnabled)
            {
                var telemetry = FuzzyLogicFanController.GetGlobalTelemetryStrings(snapshot);
                var decision = _hardware.IsSupported 
                    ? Resources.Resource.SmartAutoInactiveRequiresCustom 
                    : Resources.Resource.SmartAutoHardwareNotSupported;
                MessagingCenter.Publish(new SmartAutoTelemetryMessage(telemetry.ThermalState, telemetry.PowerLoad, decision, "-"));
            }
        }

        private async void OnPowerModeChanged(object? s, PowerModeListener.ChangedEventArgs e)
        {
            await HandleModeChangeAsync();
        }

        private async void OnThermalModeChanged(object? s, ThermalModeListener.ChangedEventArgs e)
        {
            await HandleModeChangeAsync();
        }

        private async void OnITSModeChanged(object? s, ITSModeListener.ChangedEventArgs e)
        {
            await HandleModeChangeAsync();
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
                var snapshot = _configManager.Settings.UseCachedSnapshotForForcedRefresh
                    ? _sensorProvider.LatestSnapshot
                    : null;
                await ProcessAsync(snapshot ?? new HardwareSensorSnapshot()).ConfigureAwait(false);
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
