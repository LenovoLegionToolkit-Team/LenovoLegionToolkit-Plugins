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

            _configManager = provider.ConfigManager;
            provider.ControlService.OnUIOpened();

            _viewModel = new CustomFanCurvePageViewModel(_configManager, provider.ControlService, provider.Monitoring);
            DataContext = _viewModel;

            await provider.ControlService.InitializationTask;
            
            if (!this.IsLoaded)
            {
                return;
            }
            
            _viewModel.LoadFans(provider.AvailableFanIds);
            
            _viewModel.IsProbing = false;
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (Runtime.Provider is CustomFanCurveProvider provider)
            {
                provider.ControlService?.OnUIClosed();
            }
            _viewModel?.Detach();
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
