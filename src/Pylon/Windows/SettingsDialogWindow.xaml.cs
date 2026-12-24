using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Pylon.Core.Automation;
using Pylon.Core.Scratch;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Shell;
using Wpf.Ui.Controls;

namespace Pylon.Windows;

public partial class SettingsDialogWindow : FluentWindow
{
    private readonly MainShellViewModel _shell;
    private readonly MainWindow _owner;
    private bool _isCheckingUpdate;

    public SettingsDialogWindow(MainWindow owner, MainShellViewModel shell)
    {
        InitializeComponent();
        Owner = owner;
        _owner = owner;
        _shell = shell;
        DataContext = shell;
        _shell.PropertyChanged += OnShellPropertyChanged;
        Closed += OnWindowClosed;
        Loaded += OnWindowLoaded;
        ShowCurrentVersion();
        LoadBackgroundCoreSettings();
        if (_owner.KnownAvailableAppUpdate is { IsUpdateAvailable: true } known)
        {
            ShowAvailableUpdate(known);
        }
    }

    private bool _loadingBackgroundSettings;

    private void LoadBackgroundCoreSettings()
    {
        _loadingBackgroundSettings = true;
        try
        {
            var settings = new BackgroundCoreSettingsStore().Load();
            SettingsAutoStartCheck.IsChecked = settings.AutoStartOnLogin;
            SettingsDailyRunCapBox.Text = settings.DailyRunCap.ToString();
            SettingsDailyTokenCapBox.Text = settings.DailyTokenCap.ToString();
        }
        finally
        {
            _loadingBackgroundSettings = false;
        }
    }

    private void OnAutoStartChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingBackgroundSettings)
        {
            return;
        }

        var enabled = SettingsAutoStartCheck.IsChecked == true;
        try
        {
            WindowsLoginAutoStart.SetEnabled(enabled);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, ex.Message, "자동 시작", System.Windows.MessageBoxButton.OK, MessageBoxImage.Warning);
            _loadingBackgroundSettings = true;
            try
            {
                SettingsAutoStartCheck.IsChecked = !enabled;
            }
            finally
            {
                _loadingBackgroundSettings = false;
            }

            return;
        }

        var store = new BackgroundCoreSettingsStore();
        store.Save(store.Load() with { AutoStartOnLogin = enabled });
    }

    private void OnDailyCapChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingBackgroundSettings)
        {
            return;
        }

        var store = new BackgroundCoreSettingsStore();
        var current = store.Load();
        var runs = int.TryParse(SettingsDailyRunCapBox.Text.Trim(), out var parsedRuns) ? parsedRuns : current.DailyRunCap;
        var tokens = int.TryParse(SettingsDailyTokenCapBox.Text.Trim(), out var parsedTokens) ? parsedTokens : current.DailyTokenCap;
        var saved = store.Save(current with { DailyRunCap = runs, DailyTokenCap = tokens });
        SettingsDailyRunCapBox.Text = saved.DailyRunCap.ToString();
        SettingsDailyTokenCapBox.Text = saved.DailyTokenCap.ToString();
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnWindowLoaded;
        await CheckForUpdatesAsync();
    }

    private void ShowCurrentVersion()
    {
        SettingsAppVersionText.Text = $"현재 버전 v{_owner.CurrentAppVersion}";
    }

    private void ShowAvailableUpdate(PylonUpdateCheckResult update)
    {
        SettingsAppVersionText.Text = $"현재 버전 v{update.CurrentVersion}";
        SettingsAppUpdateStatusText.Text = $"새 버전 v{update.TargetVersion}가 있습니다.";
        SettingsInstallUpdateButton.Visibility = Visibility.Visible;
    }

    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        await CheckForUpdatesAsync();
    }

    private async Task CheckForUpdatesAsync()
    {
        if (_isCheckingUpdate)
        {
            return;
        }

        _isCheckingUpdate = true;
        SettingsCheckUpdateButton.IsEnabled = false;
        SettingsInstallUpdateButton.IsEnabled = false;
        SettingsAppUpdateStatusText.Text = "최신 버전을 확인하는 중...";
        try
        {
            var result = await _owner.CheckAppUpdateNowAsync();
            if (!IsLoaded)
            {
                return;
            }

            ShowCurrentVersion();
            if (!string.IsNullOrWhiteSpace(result.ErrorMessage) && !result.IsUpdateAvailable)
            {
                SettingsAppUpdateStatusText.Text = result.ErrorMessage;
                SettingsInstallUpdateButton.Visibility = Visibility.Collapsed;
                return;
            }

            if (result.IsUpdateAvailable && !string.IsNullOrWhiteSpace(result.TargetVersion))
            {
                ShowAvailableUpdate(result);
                return;
            }

            SettingsAppUpdateStatusText.Text = "현재 최신 버전입니다.";
            SettingsInstallUpdateButton.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                SettingsAppUpdateStatusText.Text = $"업데이트 확인 실패: {ex.Message}";
            }
        }
        finally
        {
            _isCheckingUpdate = false;
            if (IsLoaded)
            {
                SettingsCheckUpdateButton.IsEnabled = true;
                SettingsInstallUpdateButton.IsEnabled = true;
            }
        }
    }

    private async void OnInstallUpdateClick(object sender, RoutedEventArgs e)
    {
        SettingsInstallUpdateButton.IsEnabled = false;
        SettingsCheckUpdateButton.IsEnabled = false;
        try
        {
            await _owner.ApplyAvailableUpdateAsync(this);
        }
        finally
        {
            if (IsLoaded)
            {
                SettingsInstallUpdateButton.IsEnabled = true;
                SettingsCheckUpdateButton.IsEnabled = true;
            }
        }
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainShellViewModel.IsSettingsDialogOpen) && !_shell.IsSettingsDialogOpen)
        {
            Close();
        }
    }

    private void OnPickScratchRootClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "낙서장 폴더 선택",
            InitialDirectory = _shell.ScratchRootDisplay
        };
        if (dialog.ShowDialog(this) == true)
        {
            _shell.SetScratchRoot(dialog.FolderName);
        }
    }

    private async void OnImportScratchZipClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "백업된 낙서장 ZIP 파일 선택",
            Filter = "ZIP 백업 파일 (*.zip)|*.zip|모든 파일 (*.*)|*.*",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true)
        {
            _shell.SettingsStatusMessage = await _shell.ImportScratchFromZipAsync(dialog.FileName);
        }
    }

    private async void OnImportScratchFolderClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "불러올 낙서 또는 scratch 폴더 선택",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true)
        {
            _shell.SettingsStatusMessage = await _shell.ImportScratchFromDirectoryAsync(dialog.FolderName);
        }
    }

    private async void OnExportScratchAllClick(object sender, RoutedEventArgs e)
    {
        if (!_shell.HasScratchPads)
        {
            _shell.SettingsStatusMessage = "백업할 낙서가 없습니다.";
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "낙서장 전체 백업 저장",
            Filter = "ZIP 압축 파일 (*.zip)|*.zip",
            DefaultExt = ".zip",
            FileName = ScratchArchive.BuildBackupFileName()
        };
        if (dialog.ShowDialog(this) == true)
        {
            _shell.SettingsStatusMessage = await _shell.ExportAllScratchAsync(dialog.FileName);
        }
    }

    private void OnOpenScratchRootClick(object sender, RoutedEventArgs e)
    {
        _shell.OpenScratchRootFolder();
    }

    private void OnOpenSkillFolderClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AgentSkillItem skill)
        {
            return;
        }

        try
        {
            if (Directory.Exists(skill.SkillDirectoryPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{skill.SkillDirectoryPath}\"")
                {
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            _shell.SettingsStatusMessage = $"폴더를 열 수 없습니다: {ex.Message}";
        }
    }

    private void OnDeleteSkillClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AgentSkillItem skill)
        {
            return;
        }

        var kindLabel = skill.IsSymlink ? "스킬 링크" : "스킬 폴더";
        var prompt = skill.IsSymlink
            ? $"'{skill.Name}' ({skill.AgentDisplayName}) {kindLabel}를 제거할까요?\n원본 대상 폴더는 유지됩니다.\n\n{skill.SkillDirectoryPath}"
            : $"'{skill.Name}' ({skill.AgentDisplayName}) {kindLabel}를 삭제할까요?\n이 작업은 되돌릴 수 없습니다.\n\n{skill.SkillDirectoryPath}";

        var answer = System.Windows.MessageBox.Show(
            this,
            prompt,
            "스킬 삭제 확인",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Warning);

        if (answer == System.Windows.MessageBoxResult.Yes)
        {
            _shell.DeleteGlobalSkillCommand.Execute(skill);
        }
    }

    private void OnOpenMcpConfigClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AgentMcpServerItem server)
        {
            return;
        }

        try
        {
            if (File.Exists(server.ConfigPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{server.ConfigPath}\"")
                {
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            _shell.SettingsStatusMessage = $"설정 파일 위치를 열 수 없습니다: {ex.Message}";
        }
    }

    private void OnDeleteMcpClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AgentMcpServerItem server)
        {
            return;
        }

        var prompt = $"'{server.Name}' ({server.AgentDisplayName}) MCP 서버를 설정 파일에서 삭제할까요?\n\n{server.ConfigPath}";
        var answer = System.Windows.MessageBox.Show(
            this,
            prompt,
            "MCP 서버 삭제 확인",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Warning);

        if (answer == System.Windows.MessageBoxResult.Yes)
        {
            _shell.DeleteGlobalMcpServerCommand.Execute(server);
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _shell.CloseSettingsCommand.Execute(null);
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _shell.PropertyChanged -= OnShellPropertyChanged;
        if (_shell.IsSettingsDialogOpen)
        {
            _shell.IsSettingsDialogOpen = false;
        }
    }
}
