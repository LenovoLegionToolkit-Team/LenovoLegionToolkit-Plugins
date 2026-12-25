using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using LenovoLegionToolkit.Lib.Resources;
using Wpf.Ui.Controls;
using TextBox = System.Windows.Controls.TextBox;

namespace LenovoLegionToolkit.Plugin.CustomFanCurve
{
    public partial class SettingsWindow : UiWindow
    {
        private readonly SettingsViewModel _viewModel;

        public SettingsWindow(CustomFanCurveConfigManager configManager, bool showApplyToAllPowerModes, bool defaultWriteRpmInHundreds)
        {
            var realCulture = Resource.Culture ?? Thread.CurrentThread.CurrentUICulture;
            this.Language = XmlLanguage.GetLanguage(realCulture.IetfLanguageTag);
            InitializeComponent();
            _viewModel = new SettingsViewModel(configManager, showApplyToAllPowerModes, defaultWriteRpmInHundreds);
            DataContext = _viewModel;
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            if (Keyboard.FocusedElement is TextBox textBox)
            {
                textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            }

            _viewModel.SaveAll();
            DialogResult = true;
            Close();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; Close(); }
    }
}
