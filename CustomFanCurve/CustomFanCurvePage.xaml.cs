using System;
using System.Threading;
using System.Windows;
using System.Windows.Markup;
using LenovoLegionToolkit.Lib.Resources;
using Wpf.Ui.Controls;

namespace LenovoLegionToolkit.Plugin.CustomFanCurve
{
    public partial class CustomFanCurvePage : UiPage
    {
        private CustomFanCurvePageViewModel? _viewModel;
        private CustomFanCurveConfigManager? _configManager;
        private int _loadVersion;
        private bool _uiOpened;

        public CustomFanCurvePage()
        {
            var realCulture = Resource.Culture ?? Thread.CurrentThread.CurrentUICulture;
            this.Language = XmlLanguage.GetLanguage(realCulture.IetfLanguageTag);
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (Runtime.Provider is not CustomFanCurveProvider provider) return;

            int version = ++_loadVersion;
            try
            {
                _configManager = provider.ConfigManager;
                if (!_uiOpened)
                {
                    provider.ControlService.OnUIOpened();
                    _uiOpened = true;
                }

                _viewModel?.Detach();
                _viewModel = new CustomFanCurvePageViewModel(_configManager, provider.ControlService, provider.Monitoring);
                DataContext = _viewModel;

                await provider.ControlService.InitializationTask;

                if (!this.IsLoaded || version != _loadVersion)
                {
                    return;
                }

                _viewModel.LoadFans(provider.AvailableFanIds);

                _viewModel.IsProbing = false;
            }
            catch (Exception ex)
            {
                Logger.Error("Loading CustomFanCurvePage failed", ex);
                if (version == _loadVersion && _viewModel != null)
                {
                    _viewModel.IsProbing = false;
                }
            }
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            ++_loadVersion;
            if (_uiOpened && Runtime.Provider is CustomFanCurveProvider provider)
            {
                provider.ControlService?.OnUIClosed();
                _uiOpened = false;
            }
            _viewModel?.Detach();
            _viewModel = null;
            DataContext = null;
        }

        private void Settings_Click(object sender, RoutedEventArgs e)
        {
            if (_configManager == null) return;

            var controlService = (Runtime.Provider as CustomFanCurveProvider)?.ControlService;
            var showApplyToAllPowerModes = controlService?.HasCustomPowerModeGate ?? true;
            var defaultWriteRpmInHundreds = controlService?.DefaultWriteRpmInHundreds ?? false;

            var window = new SettingsWindow(_configManager, showApplyToAllPowerModes, defaultWriteRpmInHundreds)
            {
                Owner = Window.GetWindow(this),
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            window.ShowDialog();
        }
    }
}
