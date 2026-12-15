using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace LenovoLegionToolkit.Plugin.CustomFanCurve
{
    public class SettingsViewModel : INotifyPropertyChanged
    {
        private readonly CustomFanCurveConfigManager _configManager;
        private readonly bool _defaultWriteRpmInHundreds;
        public bool ShowApplyToAllPowerModes { get; }

        public SettingsViewModel(CustomFanCurveConfigManager configManager, bool showApplyToAllPowerModes, bool defaultWriteRpmInHundreds)
        {
            _configManager = configManager;
            _defaultWriteRpmInHundreds = defaultWriteRpmInHundreds;
            ShowApplyToAllPowerModes = showApplyToAllPowerModes;
            var s = configManager.Settings;

            _isCustomFanEnabled = s.IsCustomFanEnabled;
            _applyToAllPowerModes = s.ApplyToAllPowerModes;
            _debugMode = s.DebugMode;
            _sensorIntervalMs = s.SensorIntervalMs;
            _calculationDelayMs = s.CalculationDelayMs;
            _isSmartAutoEnabled = s.IsSmartAutoEnabled;
            _syncFanLevel = s.SyncFanLevel;
            _ignoreZeroTemperature = s.IgnoreZeroTemperature;
            _alwaysWriteRpm = s.AlwaysWriteRpm;
            _writeRpmInHundreds = s.WriteRpmInHundreds;
            _forceWriteWhenRpmZero = s.ForceWriteWhenRpmZero;
            _minimumRpmChangeToApply = s.MinimumRpmChangeToApply;
            _minimumSpeedPercent = s.MinimumSpeedPercent;
            _spinUpBoostEnabled = s.SpinUpBoostEnabled;
            _spinUpBoostRpm = s.SpinUpBoostRpm;
            _spinUpBoostDurationMs = s.SpinUpBoostDurationMs;
            _forceRefreshOnModeSwitch = s.ForceRefreshOnModeSwitch;
            _modeSwitchRefreshCount = s.ModeSwitchRefreshCount;
            _modeSwitchRefreshDelayMs = s.ModeSwitchRefreshDelayMs;
            _forceRefreshOnEnable = s.ForceRefreshOnEnable;
            _clearCachedStateWhenLeavingCustomMode = s.ClearCachedStateWhenLeavingCustomMode;
            _uiUpdateIntervalMs = s.UiUpdateIntervalMs;
            _useCachedSnapshotForForcedRefresh = s.UseCachedSnapshotForForcedRefresh;
            _enableMaxFanWriteEachCycle = s.EnableMaxFanWriteEachCycle;
            
            _emaAlpha = s.EmaAlpha;
            _stepDownRateRpmPerSec = s.StepDownRateRpmPerSec;
            _stepDownSpamProtectionDelta = s.StepDownSpamProtectionDelta;
            _uiDebounceDelayMs = s.UiDebounceDelayMs;
            _safeMinTemp = s.SafeMinTemp;
            _safeMaxTemp = s.SafeMaxTemp;
            _criticalTemp = s.CriticalTemp;
            _safeMaxPercentAtMaxTemp = s.SafeMaxPercentAtMaxTemp;

            _enableAcousticOffset = s.EnableAcousticOffset;
            _acousticOffsetDeltaRpm = s.AcousticOffsetDeltaRpm;
            _acousticOffsetAddRpm = s.AcousticOffsetAddRpm;
            _hysteresisDeadzoneTemp = s.HysteresisDeadzoneTemp;
            _derivativeSpikeThreshold = s.DerivativeSpikeThreshold;
            _derivativeLookaheadSeconds = s.DerivativeLookaheadSeconds;

            _enablePredictiveEngine = s.EnablePredictiveEngine;
            _enableHysteresis = s.EnableHysteresis;
            _enableStepDownGlide = s.EnableStepDownGlide;
            _enableThermalSafetyNet = s.EnableThermalSafetyNet;
            _enableEma = s.EnableEma;
            
            _enableMinimumRpmChangeToApply = s.EnableMinimumRpmChangeToApply;
            ResetToDefaultsCommand = new RelayCommand(ResetToDefaults);
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public void SaveAll()
        {
            _configManager.UpdateSettings(s =>
            {
                s.IsCustomFanEnabled = _isCustomFanEnabled;
                s.ApplyToAllPowerModes = _applyToAllPowerModes;
                s.DebugMode = _debugMode;
                s.SensorIntervalMs = _sensorIntervalMs;
                s.CalculationDelayMs = _calculationDelayMs;
                s.IsSmartAutoEnabled = _isSmartAutoEnabled;
                s.SyncFanLevel = _syncFanLevel;
                s.IgnoreZeroTemperature = _ignoreZeroTemperature;
                s.AlwaysWriteRpm = _alwaysWriteRpm;
                s.WriteRpmInHundreds = _writeRpmInHundreds;
                s.ForceWriteWhenRpmZero = _forceWriteWhenRpmZero;
                s.MinimumRpmChangeToApply = _minimumRpmChangeToApply;
                s.MinimumSpeedPercent = _minimumSpeedPercent;
                s.SpinUpBoostEnabled = _spinUpBoostEnabled;
                s.SpinUpBoostRpm = _spinUpBoostRpm;
                s.SpinUpBoostDurationMs = _spinUpBoostDurationMs;
                s.ForceRefreshOnModeSwitch = _forceRefreshOnModeSwitch;
                s.ModeSwitchRefreshCount = _modeSwitchRefreshCount;
                s.ModeSwitchRefreshDelayMs = _modeSwitchRefreshDelayMs;
                s.ForceRefreshOnEnable = _forceRefreshOnEnable;
                s.ClearCachedStateWhenLeavingCustomMode = _clearCachedStateWhenLeavingCustomMode;
                s.UiUpdateIntervalMs = _uiUpdateIntervalMs;
                s.UseCachedSnapshotForForcedRefresh = _useCachedSnapshotForForcedRefresh;
                s.EnableMaxFanWriteEachCycle = _enableMaxFanWriteEachCycle;

                s.EmaAlpha = _emaAlpha;
                s.StepDownRateRpmPerSec = _stepDownRateRpmPerSec;
                s.StepDownSpamProtectionDelta = _stepDownSpamProtectionDelta;
                s.UiDebounceDelayMs = _uiDebounceDelayMs;
                s.SafeMinTemp = _safeMinTemp;
                s.SafeMaxTemp = _safeMaxTemp;
                s.CriticalTemp = _criticalTemp;
                s.SafeMaxPercentAtMaxTemp = _safeMaxPercentAtMaxTemp;

                s.EnableAcousticOffset = _enableAcousticOffset;
                s.AcousticOffsetDeltaRpm = _acousticOffsetDeltaRpm;
                s.AcousticOffsetAddRpm = _acousticOffsetAddRpm;
                s.HysteresisDeadzoneTemp = _hysteresisDeadzoneTemp;
                s.DerivativeSpikeThreshold = _derivativeSpikeThreshold;
                s.DerivativeLookaheadSeconds = _derivativeLookaheadSeconds;

                s.EnablePredictiveEngine = _enablePredictiveEngine;
                s.EnableHysteresis = _enableHysteresis;
                s.EnableStepDownGlide = _enableStepDownGlide;
                s.EnableThermalSafetyNet = _enableThermalSafetyNet;
                s.EnableEma = _enableEma;

                s.EnableMinimumRpmChangeToApply = _enableMinimumRpmChangeToApply;
            });
        }

        private bool _isCustomFanEnabled;
        public bool IsCustomFanEnabled
        {
            get => _isCustomFanEnabled;
            set
            {
                if (_isCustomFanEnabled != value)
                {
                    _isCustomFanEnabled = value;
                    OnPropertyChanged();
                }
            }
        }

        private bool _applyToAllPowerModes;
        public bool ApplyToAllPowerModes
        {
            get => _applyToAllPowerModes;
            set
            {
                if (_applyToAllPowerModes != value)
                {
                    _applyToAllPowerModes = value;
                    OnPropertyChanged();
                }
            }
        }

        private bool _debugMode;
        public bool DebugMode
        {
            get => _debugMode;
            set
            {
                if (_debugMode != value)
                {
                    _debugMode = value;
                    OnPropertyChanged();
                }
            }
        }

        private int _sensorIntervalMs;
        public int SensorIntervalMs
        {
            get => _sensorIntervalMs;
            set
            {
                if (_sensorIntervalMs != value)
                {
                    _sensorIntervalMs = value;
                    OnPropertyChanged();
                }
            }
        }

        private int _calculationDelayMs;
        public int CalculationDelayMs
        {
            get => _calculationDelayMs;
            set
            {
                if (_calculationDelayMs != value)
                {
                    _calculationDelayMs = value;
                    OnPropertyChanged();
                }
            }
        }

        private bool _isSmartAutoEnabled;
        public bool IsSmartAutoEnabled
        {
            get => _isSmartAutoEnabled;
            set
            {
                if (_isSmartAutoEnabled != value)
                {
                    _isSmartAutoEnabled = value;
                    OnPropertyChanged();
                }
            }
        }

        private bool _syncFanLevel;
        public bool SyncFanLevel
        {
            get => _syncFanLevel;
            set
            {
                if (_syncFanLevel != value)
                {
                    _syncFanLevel = value;
                    OnPropertyChanged();
                }
            }
        }


        private bool _ignoreZeroTemperature;
        public bool IgnoreZeroTemperature
        {
            get => _ignoreZeroTemperature;
            set
            {
                if (_ignoreZeroTemperature != value)
                {
                    _ignoreZeroTemperature = value;
                    OnPropertyChanged();
                }
            }
        }

        private bool _alwaysWriteRpm;
        public bool AlwaysWriteRpm
        {
            get => _alwaysWriteRpm;
            set
            {
                if (_alwaysWriteRpm != value)
                {
                    _alwaysWriteRpm = value;
                    OnPropertyChanged();
                }
            }
        }

        private bool _writeRpmInHundreds;
        public bool WriteRpmInHundreds
        {
            get => _writeRpmInHundreds;
            set
            {
                if (_writeRpmInHundreds != value)
                {
                    _writeRpmInHundreds = value;
                    OnPropertyChanged();
                }
            }
        }

        private bool _forceWriteWhenRpmZero;
        public bool ForceWriteWhenRpmZero
        {
            get => _forceWriteWhenRpmZero;
            set
            {
                if (_forceWriteWhenRpmZero != value)
                {
                    _forceWriteWhenRpmZero = value;
                    OnPropertyChanged();
                }
            }
        }

        private int _minimumRpmChangeToApply;
        public int MinimumRpmChangeToApply
        {
            get => _minimumRpmChangeToApply;
            set
            {
                if (_minimumRpmChangeToApply != value)
                {
                    _minimumRpmChangeToApply = value;
                    OnPropertyChanged();
                }
            }
        }

        private int _minimumSpeedPercent;
        public int MinimumSpeedPercent
        {
            get => _minimumSpeedPercent;
            set
            {
                int clamped = Math.Clamp(value, 0, 100);
                if (_minimumSpeedPercent != clamped)
                {
                    _minimumSpeedPercent = clamped;
                    OnPropertyChanged();
                }
            }
        }

        private bool _spinUpBoostEnabled;
        public bool SpinUpBoostEnabled
        {
            get => _spinUpBoostEnabled;
            set
            {
                if (_spinUpBoostEnabled != value)
                {
                    _spinUpBoostEnabled = value;
                    OnPropertyChanged();
                }
            }
        }

        private int _spinUpBoostRpm;
        public int SpinUpBoostRpm
        {
            get => _spinUpBoostRpm;
            set
            {
                if (_spinUpBoostRpm != value)
                {
                    _spinUpBoostRpm = value;
                    OnPropertyChanged();
                }
            }
        }

        private int _spinUpBoostDurationMs;
        public int SpinUpBoostDurationMs
        {
            get => _spinUpBoostDurationMs;
            set
            {
                if (_spinUpBoostDurationMs != value)
                {
                    _spinUpBoostDurationMs = value;
                    OnPropertyChanged();
                }
            }
        }

        private bool _forceRefreshOnModeSwitch;
        public bool ForceRefreshOnModeSwitch
        {
            get => _forceRefreshOnModeSwitch;
            set
            {
                if (_forceRefreshOnModeSwitch != value)
                {
                    _forceRefreshOnModeSwitch = value;
                    OnPropertyChanged();
                }
            }
        }

        private int _modeSwitchRefreshCount;
        public int ModeSwitchRefreshCount
        {
            get => _modeSwitchRefreshCount;
            set
            {
                if (_modeSwitchRefreshCount != value)
                {
                    _modeSwitchRefreshCount = value;
                    OnPropertyChanged();
                }
            }
        }

        private int _modeSwitchRefreshDelayMs;
        public int ModeSwitchRefreshDelayMs
        {
            get => _modeSwitchRefreshDelayMs;
            set
            {
                if (_modeSwitchRefreshDelayMs != value)
                {
                    _modeSwitchRefreshDelayMs = value;
                    OnPropertyChanged();
                }
            }
        }

        private bool _forceRefreshOnEnable;
        public bool ForceRefreshOnEnable
        {
            get => _forceRefreshOnEnable;
            set
            {
                if (_forceRefreshOnEnable != value)
                {
                    _forceRefreshOnEnable = value;
                    OnPropertyChanged();
                }
            }
        }

        private bool _clearCachedStateWhenLeavingCustomMode;
        public bool ClearCachedStateWhenLeavingCustomMode
        {
            get => _clearCachedStateWhenLeavingCustomMode;
            set
            {
                if (_clearCachedStateWhenLeavingCustomMode != value)
                {
                    _clearCachedStateWhenLeavingCustomMode = value;
                    OnPropertyChanged();
                }
            }
        }

        private int _uiUpdateIntervalMs;
        public int UiUpdateIntervalMs
        {
            get => _uiUpdateIntervalMs;
            set
            {
                if (_uiUpdateIntervalMs != value)
                {
                    _uiUpdateIntervalMs = value;
                    OnPropertyChanged();
                }
            }
        }

        private bool _useCachedSnapshotForForcedRefresh;
        public bool UseCachedSnapshotForForcedRefresh
        {
            get => _useCachedSnapshotForForcedRefresh;
            set
            {
                if (_useCachedSnapshotForForcedRefresh != value)
                {
                    _useCachedSnapshotForForcedRefresh = value;
                    OnPropertyChanged();
                }
            }
        }

        private bool _enableMaxFanWriteEachCycle;
        public bool EnableMaxFanWriteEachCycle
        {
            get => _enableMaxFanWriteEachCycle;
            set
            {
                if (_enableMaxFanWriteEachCycle != value)
                {
                    _enableMaxFanWriteEachCycle = value;
                    OnPropertyChanged();
                }
            }
        }

        private double _emaAlpha;
        public double EmaAlpha
        {
            get => _emaAlpha;
            set { var v = Math.Clamp(value, 0.0001, 1.0); if (Math.Abs(_emaAlpha - v) > 0.00001) { _emaAlpha = v; OnPropertyChanged(); } }
        }

        private int _stepDownRateRpmPerSec;
        public int StepDownRateRpmPerSec
        {
            get => _stepDownRateRpmPerSec;
            set { if (_stepDownRateRpmPerSec != value) { _stepDownRateRpmPerSec = value; OnPropertyChanged(); } }
        }

        private int _stepDownSpamProtectionDelta;
        public int StepDownSpamProtectionDelta
        {
            get => _stepDownSpamProtectionDelta;
            set { if (_stepDownSpamProtectionDelta != value) { _stepDownSpamProtectionDelta = value; OnPropertyChanged(); } }
        }

        private int _uiDebounceDelayMs;
        public int UiDebounceDelayMs
        {
            get => _uiDebounceDelayMs;
            set { if (_uiDebounceDelayMs != value) { _uiDebounceDelayMs = value; OnPropertyChanged(); } }
        }

        private int _safeMinTemp;
        public int SafeMinTemp
        {
            get => _safeMinTemp;
            set { if (_safeMinTemp != value) { _safeMinTemp = value; OnPropertyChanged(); } }
        }

        private int _safeMaxTemp;
        public int SafeMaxTemp
        {
            get => _safeMaxTemp;
            set { if (_safeMaxTemp != value) { _safeMaxTemp = value; OnPropertyChanged(); } }
        }

        private int _criticalTemp;
        public int CriticalTemp
        {
            get => _criticalTemp;
            set { if (_criticalTemp != value) { _criticalTemp = value; OnPropertyChanged(); } }
        }

        private int _safeMaxPercentAtMaxTemp;
        public int SafeMaxPercentAtMaxTemp
        {
            get => _safeMaxPercentAtMaxTemp;
            set
            {
                int clamped = Math.Clamp(value, 0, 100);
                if (_safeMaxPercentAtMaxTemp != clamped)
                {
                    _safeMaxPercentAtMaxTemp = clamped;
                    OnPropertyChanged();
                }
            }
        }

        private bool _enableAcousticOffset;
        public bool EnableAcousticOffset
        {
            get => _enableAcousticOffset;
            set { if (_enableAcousticOffset != value) { _enableAcousticOffset = value; OnPropertyChanged(); } }
        }

        private int _acousticOffsetDeltaRpm;
        public int AcousticOffsetDeltaRpm
        {
            get => _acousticOffsetDeltaRpm;
            set { var v = Math.Max(0, value); if (_acousticOffsetDeltaRpm != v) { _acousticOffsetDeltaRpm = v; OnPropertyChanged(); } }
        }

        private int _acousticOffsetAddRpm;
        public int AcousticOffsetAddRpm
        {
            get => _acousticOffsetAddRpm;
            set { var v = Math.Max(0, value); if (_acousticOffsetAddRpm != v) { _acousticOffsetAddRpm = v; OnPropertyChanged(); } }
        }

        private int _hysteresisDeadzoneTemp;
        public int HysteresisDeadzoneTemp
        {
            get => _hysteresisDeadzoneTemp;
            set { var v = Math.Max(0, value); if (_hysteresisDeadzoneTemp != v) { _hysteresisDeadzoneTemp = v; OnPropertyChanged(); } }
        }

        private int _derivativeSpikeThreshold;
        public int DerivativeSpikeThreshold
        {
            get => _derivativeSpikeThreshold;
            set { var v = Math.Max(0, value); if (_derivativeSpikeThreshold != v) { _derivativeSpikeThreshold = v; OnPropertyChanged(); } }
        }

        private int _derivativeLookaheadSeconds;
        public int DerivativeLookaheadSeconds
        {
            get => _derivativeLookaheadSeconds;
            set { var v = Math.Max(0, value); if (_derivativeLookaheadSeconds != v) { _derivativeLookaheadSeconds = v; OnPropertyChanged(); } }
        }

        private bool _enablePredictiveEngine;
        public bool EnablePredictiveEngine
        {
            get => _enablePredictiveEngine;
            set { if (_enablePredictiveEngine != value) { _enablePredictiveEngine = value; OnPropertyChanged(); } }
        }

        private bool _enableHysteresis;
        public bool EnableHysteresis
        {
            get => _enableHysteresis;
            set { if (_enableHysteresis != value) { _enableHysteresis = value; OnPropertyChanged(); } }
        }

        private bool _enableStepDownGlide;
        public bool EnableStepDownGlide
        {
            get => _enableStepDownGlide;
            set { if (_enableStepDownGlide != value) { _enableStepDownGlide = value; OnPropertyChanged(); } }
        }

        private bool _enableThermalSafetyNet;
        public bool EnableThermalSafetyNet
        {
            get => _enableThermalSafetyNet;
            set { if (_enableThermalSafetyNet != value) { _enableThermalSafetyNet = value; OnPropertyChanged(); } }
        }

        private bool _enableEma;
        public bool EnableEma
        {
            get => _enableEma;
            set { if (_enableEma != value) { _enableEma = value; OnPropertyChanged(); } }
        }

        private bool _enableMinimumRpmChangeToApply;
        public bool EnableMinimumRpmChangeToApply
        {
            get => _enableMinimumRpmChangeToApply;
            set { if (_enableMinimumRpmChangeToApply != value) { _enableMinimumRpmChangeToApply = value; OnPropertyChanged(); } }
        }

        public ICommand ResetToDefaultsCommand { get; }

        public void ResetToDefaults()
        {
            var defaultSettings = new CustomFanCurveSettings();

            IsCustomFanEnabled = defaultSettings.IsCustomFanEnabled;
            ApplyToAllPowerModes = defaultSettings.ApplyToAllPowerModes;
            DebugMode = defaultSettings.DebugMode;
            SensorIntervalMs = defaultSettings.SensorIntervalMs;
            CalculationDelayMs = defaultSettings.CalculationDelayMs;
            IsSmartAutoEnabled = defaultSettings.IsSmartAutoEnabled;
            SyncFanLevel = defaultSettings.SyncFanLevel;
            IgnoreZeroTemperature = defaultSettings.IgnoreZeroTemperature;
            AlwaysWriteRpm = defaultSettings.AlwaysWriteRpm;
            WriteRpmInHundreds = _defaultWriteRpmInHundreds;
            ForceWriteWhenRpmZero = defaultSettings.ForceWriteWhenRpmZero;
            MinimumRpmChangeToApply = defaultSettings.MinimumRpmChangeToApply;
            MinimumSpeedPercent = defaultSettings.MinimumSpeedPercent;
            SpinUpBoostEnabled = defaultSettings.SpinUpBoostEnabled;
            SpinUpBoostRpm = defaultSettings.SpinUpBoostRpm;
            SpinUpBoostDurationMs = defaultSettings.SpinUpBoostDurationMs;
            ForceRefreshOnModeSwitch = defaultSettings.ForceRefreshOnModeSwitch;
            ModeSwitchRefreshCount = defaultSettings.ModeSwitchRefreshCount;
            ModeSwitchRefreshDelayMs = defaultSettings.ModeSwitchRefreshDelayMs;
            ForceRefreshOnEnable = defaultSettings.ForceRefreshOnEnable;
            ClearCachedStateWhenLeavingCustomMode = defaultSettings.ClearCachedStateWhenLeavingCustomMode;
            UiUpdateIntervalMs = defaultSettings.UiUpdateIntervalMs;
            UseCachedSnapshotForForcedRefresh = defaultSettings.UseCachedSnapshotForForcedRefresh;
            EnableMaxFanWriteEachCycle = defaultSettings.EnableMaxFanWriteEachCycle;
            
            EmaAlpha = defaultSettings.EmaAlpha;
            StepDownRateRpmPerSec = defaultSettings.StepDownRateRpmPerSec;
            StepDownSpamProtectionDelta = defaultSettings.StepDownSpamProtectionDelta;
            UiDebounceDelayMs = defaultSettings.UiDebounceDelayMs;
            SafeMinTemp = defaultSettings.SafeMinTemp;
            SafeMaxTemp = defaultSettings.SafeMaxTemp;
            CriticalTemp = defaultSettings.CriticalTemp;
            SafeMaxPercentAtMaxTemp = defaultSettings.SafeMaxPercentAtMaxTemp;

            EnableAcousticOffset = defaultSettings.EnableAcousticOffset;
            AcousticOffsetDeltaRpm = defaultSettings.AcousticOffsetDeltaRpm;
            AcousticOffsetAddRpm = defaultSettings.AcousticOffsetAddRpm;
            HysteresisDeadzoneTemp = defaultSettings.HysteresisDeadzoneTemp;
            DerivativeSpikeThreshold = defaultSettings.DerivativeSpikeThreshold;
            DerivativeLookaheadSeconds = defaultSettings.DerivativeLookaheadSeconds;

            EnablePredictiveEngine = defaultSettings.EnablePredictiveEngine;
            EnableHysteresis = defaultSettings.EnableHysteresis;
            EnableStepDownGlide = defaultSettings.EnableStepDownGlide;
            EnableThermalSafetyNet = defaultSettings.EnableThermalSafetyNet;
            EnableEma = defaultSettings.EnableEma;

            EnableMinimumRpmChangeToApply = defaultSettings.EnableMinimumRpmChangeToApply;
        }

        protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
