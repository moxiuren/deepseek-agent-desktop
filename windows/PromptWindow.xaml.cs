using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace DeepSeek
{
    public partial class PromptWindow : Window
    {
        private readonly MainWindow _mainWindow;
        private PromptConfig _config;
        private bool _isUpdatingUi = false;

        public PromptWindow(MainWindow mainWindow)
        {
            _mainWindow = mainWindow ?? throw new ArgumentNullException(nameof(mainWindow));
            InitializeComponent();
            Owner = mainWindow;

            _config = PromptConfig.LoadOrCreate();
            PopulateUiFromConfig();
        }

        private void PopulateUiFromConfig()
        {
            _isUpdatingUi = true;
            try
            {
                switch (_config.ActiveMode?.ToLowerInvariant())
                {
                    case "ptc":
                        rbPtc.IsChecked = true;
                        break;
                    case "plan":
                        rbPlan.IsChecked = true;
                        break;
                    case "standard":
                    default:
                        rbStandard.IsChecked = true;
                        break;
                }

                txtBaseProtocol.Text = _config.BaseProtocol;
                txtSoul.Text = _config.SoulText;
                txtFullPrompt.Text = _config.AssembleFullPrompt();
                lblStatus.Text = $"已加载: {PromptConfig.ConfigFilePath}";
            }
            finally
            {
                _isUpdatingUi = false;
            }
        }

        private void Mode_Checked(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingUi) return;

            if (rbPtc.IsChecked == true) _config.ActiveMode = "ptc";
            else if (rbPlan.IsChecked == true) _config.ActiveMode = "plan";
            else _config.ActiveMode = "standard";

            _isUpdatingUi = true;
            try
            {
                txtFullPrompt.Text = _config.AssembleFullPrompt();
                lblStatus.Text = $"模式已切换为 [{_config.ActiveMode}]";
            }
            finally
            {
                _isUpdatingUi = false;
            }
        }

        private void TxtComponents_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isUpdatingUi) return;

            _config.BaseProtocol = txtBaseProtocol.Text;
            _config.SoulText = txtSoul.Text;

            _isUpdatingUi = true;
            try
            {
                txtFullPrompt.Text = _config.AssembleFullPrompt();
            }
            finally
            {
                _isUpdatingUi = false;
            }
        }

        private void TxtFullPrompt_TextChanged(object sender, TextChangedEventArgs e)
        {
            // 允许用户直接在组装预览中微调
        }

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            SyncConfigFromUi();
            PromptConfig.Save(_config);
            _mainWindow.SyncTopBarMode(_config.ActiveMode);
            lblStatus.Text = $"配置已保存并应用 ({DateTime.Now:HH:mm:ss})";
        }

        private async void BtnInject_Click(object sender, RoutedEventArgs e)
        {
            SyncConfigFromUi();
            PromptConfig.Save(_config);
            _mainWindow.SyncTopBarMode(_config.ActiveMode);
            lblStatus.Text = "正在注入网页...";

            string promptToInject = txtFullPrompt.Text;
            if (string.IsNullOrWhiteSpace(promptToInject))
            {
                promptToInject = _config.AssembleFullPrompt();
            }

            bool ok = await _mainWindow.InjectPromptDirectAsync(promptToInject);
            if (ok)
            {
                lblStatus.Text = $"注入成功并已发送 ({DateTime.Now:HH:mm:ss})";
            }
            else
            {
                lblStatus.Text = "注入失败，请检查网页是否就绪";
            }
        }

        private void BtnReset_Click(object sender, RoutedEventArgs e)
        {
            var res = MessageBox.Show(
                "确认重置为系统权威基准预设（铁律八条底座 + 52行完整版Soul）？\n自定义改动将被覆盖。",
                "恢复权威基准",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (res == MessageBoxResult.Yes)
            {
                _config.ResetToDefault();
                PromptConfig.Save(_config);
                PopulateUiFromConfig();
                lblStatus.Text = "已恢复为权威基准预设！";
            }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void SyncConfigFromUi()
        {
            if (rbPtc.IsChecked == true) _config.ActiveMode = "ptc";
            else if (rbPlan.IsChecked == true) _config.ActiveMode = "plan";
            else _config.ActiveMode = "standard";

            _config.BaseProtocol = txtBaseProtocol.Text;
            _config.SoulText = txtSoul.Text;
        }
    }
}
