using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Shell;
using Wpf.Ui.Controls;

namespace Pylon.Windows;

public partial class SettingsDialogWindow : FluentWindow
{
    private readonly MainShellViewModel _shell;

    public SettingsDialogWindow(Window owner, MainShellViewModel shell)
    {
        InitializeComponent();
        Owner = owner;
        _shell = shell;
        DataContext = shell;
        _shell.PropertyChanged += OnShellPropertyChanged;
        Closed += OnWindowClosed;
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
