using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Messaging;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.Utils;
using LenovoLegionToolkit.Plugin.CustomFanCurve.Resources;

namespace LenovoLegionToolkit.Plugin.CustomFanCurve
{
    public class CustomFanCurvePageViewModel : INotifyPropertyChanged
    {
        private readonly CustomFanCurveConfigManager _configManager;
        private readonly CustomFanCurveService _controlService;
        private readonly ICustomFanMonitoringService _monitoring;
        private readonly ApplicationSettings? _appSettings;

        public event PropertyChangedEventHandler? PropertyChanged;

        public ObservableCollection<CustomFanCurveControlViewModel> FanViewModels { get; } = new();

        private static int _lastSelectedFanId = 1;

        public bool IsHardwareSensorsEnabled => _appSettings?.Store.EnableHardwareSensors ?? false;
        public bool IsHardwareSensorsWarningVisible => !IsHardwareSensorsEnabled;

        public string HardwareSensorsWarningDescription => PawnIOHelper.IsPawnIOInstalled()
            ? (Resource.ResourceManager.GetString("HardwareSensorsWarningDescription") ?? "Hardware sensors background polling must be enabled in settings for Custom Fan Curve to function.")
            : (Resource.ResourceManager.GetString("PawnIOWarningDescription") ?? "You need to install PawnIO first to use hardware sensors!");

        public bool IsPowerModeWarningVisible => !IsProbing && (_controlService?.IsBlockedByPowerMode ?? false);

        public string PowerModeWarningDescription => Resource.ResourceManager.GetString("CustomFanPowerModeWarningDescription")
            ?? "Custom Fan Curve is enabled but inactive until you switch to Custom mode or enable \"Apply to All Power Modes\" in Settings.";

        private CustomFanCurveControlViewModel? _selectedFanViewModel;
        public CustomFanCurveControlViewModel? SelectedFanViewModel
        {
            get => _selectedFanViewModel;
            set
            {
                _selectedFanViewModel = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsSettingsEnabled));
                if (value != null)
                {
                    _lastSelectedFanId = value.FanId;
                }
            }
        }

        public bool IsCustomFanEnabled
        {
            get => _configManager?.Settings.IsCustomFanEnabled ?? false;
            set
            {
                if (_controlService != null && IsCustomFanEnabled != value)
                {
                    _ = _controlService.SetCustomFanEnabled(value);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsSettingsEnabled));
                }
            }
        }

        private bool _isProbing = true;
        public bool IsProbing
        {
            get => _isProbing;
            set
            {
                if (_isProbing != value)
                {
                    _isProbing = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsUiEnabled));
                    OnPropertyChanged(nameof(IsPowerModeWarningVisible));
                }
            }
        }

        public bool IsUiEnabled => !_isProbing;

        public bool IsSmartAutoEnabled => _configManager?.Settings.IsSmartAutoEnabled ?? false;
        public bool IsSettingsEnabled => IsCustomFanEnabled && !IsSmartAutoEnabled && SelectedFanViewModel != null;

        public bool IsFullSpeed
        {
            get => _configManager?.Settings.IsFullSpeed ?? false;
            set
            {
                if (_controlService != null && IsFullSpeed != value)
                {
                    _ = _controlService.SetFullSpeed(value);
                    OnPropertyChanged();
                }
            }
        }

        private string _dashboardThermalState = "-";
        public string DashboardThermalState { get => _dashboardThermalState; set { _dashboardThermalState = value; OnPropertyChanged(); } }

        private SmartAutoThermalLevel _dashboardThermalLevel = SmartAutoThermalLevel.Unknown;
        public SmartAutoThermalLevel DashboardThermalLevel { get => _dashboardThermalLevel; set { _dashboardThermalLevel = value; OnPropertyChanged(); } }

        private string _dashboardPowerLoad = "-";
        public string DashboardPowerLoad { get => _dashboardPowerLoad; set { _dashboardPowerLoad = value; OnPropertyChanged(); } }

        private SmartAutoPowerLevel _dashboardPowerLevel = SmartAutoPowerLevel.Unknown;
        public SmartAutoPowerLevel DashboardPowerLevel { get => _dashboardPowerLevel; set { _dashboardPowerLevel = value; OnPropertyChanged(); } }

        private string _dashboardDecision = "-";
        public string DashboardDecision { get => _dashboardDecision; set { _dashboardDecision = value; OnPropertyChanged(); } }

        private string _dashboardOutput = "-";
        public string DashboardOutput { get => _dashboardOutput; set { _dashboardOutput = value; OnPropertyChanged(); } }

        public ICommand ToggleFullSpeedCommand { get; }
        public ICommand AddNodeCommand { get; }

        public CustomFanCurvePageViewModel() { }

        internal CustomFanCurvePageViewModel(CustomFanCurveConfigManager configManager, CustomFanCurveService controlService, ICustomFanMonitoringService monitoring)
        {
            _configManager = configManager;
            _controlService = controlService;
            _monitoring = monitoring;
            try
            {
                _appSettings = IoCContainer.Resolve<ApplicationSettings>();
            }
            catch { /* Ignore */ }

            ToggleFullSpeedCommand = new RelayCommand(() => IsFullSpeed = !IsFullSpeed);
            AddNodeCommand = new RelayCommand(() => SelectedFanViewModel?.AddNodeCommand.Execute(null));

            _configManager.SettingsChanged += OnSettingsChanged;
            if (_controlService != null)
            {
                _controlService.StateChanged += OnControlStateChanged;
            }
            MessagingCenter.Subscribe<SmartAutoTelemetryMessage>(this, OnSmartAutoTelemetry);

            OnSettingsChanged();
        }

        public void LoadFans(IReadOnlyList<int> fanIds)
        {
            foreach (var vm in FanViewModels)
            {
                vm.Detach();
            }
            FanViewModels.Clear();
            for (int i = 0; i < fanIds.Count; i++)
            {
                var fanId = fanIds[i];
                var entry = _configManager.GetEntry(fanId);
                if (entry == null)
                {
                    entry = new CustomFanCurveEntry { FanId = fanId };
                    _configManager.SaveEntry(entry);
                }
                if (entry.CurveNodes.Count > 0)
                {
                    string displayName = i switch
                    {
                        0 => Resource.CpuFan,
                        1 => Resource.GpuFan,
                        _ => fanIds.Count > 3 ? $"{Resource.SystemFan} {i - 1}" : Resource.SystemFan
                    };
                    FanViewModels.Add(new CustomFanCurveControlViewModel(entry, _configManager, _monitoring, displayName));
                }
            }
            if (FanViewModels.Count > 0)
            {
                var selected = FanViewModels[0];
                foreach (var vm in FanViewModels)
                {
                    if (vm.FanId == _lastSelectedFanId)
                    {
                        selected = vm;
                        break;
                    }
                }
                SelectedFanViewModel = selected;
            }
            else
            {
                SelectedFanViewModel = null;
            }
        }

        private volatile bool _detached;

        private void OnControlStateChanged()
        {
            if (_detached)
                return;

            Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                if (!_detached)
                {
                    OnPropertyChanged(nameof(IsPowerModeWarningVisible));
                }
            });
        }

        private void OnSettingsChanged()
        {
            OnPropertyChanged(nameof(IsCustomFanEnabled));
            OnPropertyChanged(nameof(IsSmartAutoEnabled));
            OnPropertyChanged(nameof(IsFullSpeed));
            OnPropertyChanged(nameof(IsSettingsEnabled));
            OnPropertyChanged(nameof(IsPowerModeWarningVisible));
        }

        private void OnSmartAutoTelemetry(SmartAutoTelemetryMessage msg)
        {
            Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                DashboardThermalState = msg.ThermalState;
                DashboardPowerLoad = msg.PowerLoad;
                DashboardDecision = msg.Decision;
                DashboardOutput = msg.OutputState;
                DashboardThermalLevel = msg.ThermalLevel;
                DashboardPowerLevel = msg.PowerLevel;
            });
        }

        public void Detach()
        {
            _detached = true;
            MessagingCenter.Unsubscribe<SmartAutoTelemetryMessage>(this);
            if (_configManager != null) _configManager.SettingsChanged -= OnSettingsChanged;
            if (_controlService != null) _controlService.StateChanged -= OnControlStateChanged;
            foreach (var vm in FanViewModels)
            {
                vm.Detach();
            }
        }

        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
