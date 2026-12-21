using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Shell;
using Wpf.Ui.Controls;

namespace Pylon.Windows;

public partial class DetachedSessionsDialogWindow : FluentWindow
{
    private readonly MainShellViewModel _shell;
    private readonly ObservableCollection<DetachedSessionRow> _rows = [];

    private sealed class DetachedSessionRow
    {
        public DaemonSessionInfo Session { get; }
        public string DisplayTitle { get; }
        public string WorkingDirectory => Session.WorkingDirectory;
        public string AgentBadge { get; }
        public string MetaText { get; }

        public DetachedSessionRow(DaemonSessionInfo session)
        {
            Session = session;
            var folder = Path.GetFileName(session.WorkingDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            DisplayTitle = !string.IsNullOrWhiteSpace(session.DisplayName)
                ? session.DisplayName
                : string.IsNullOrWhiteSpace(folder) ? session.SessionKey : folder;
            AgentBadge = string.IsNullOrWhiteSpace(session.ActiveAgent)
                ? string.Empty
                : string.IsNullOrWhiteSpace(session.AgentStatus) || string.Equals(session.AgentStatus, "unknown", StringComparison.OrdinalIgnoreCase)
                    ? $"· {session.ActiveAgent}"
                    : $"· {session.ActiveAgent} ({session.AgentStatus})";
            MetaText = $"{session.SessionKey} · 시작 {session.CreatedAt.ToLocalTime():MM-dd HH:mm}";
        }
    }

    public DetachedSessionsDialogWindow(Window owner, MainShellViewModel shell, IReadOnlyList<DaemonSessionInfo> sessions)
    {
        InitializeComponent();
        Owner = owner;
        _shell = shell;
        foreach (var session in sessions)
        {
            _rows.Add(new DetachedSessionRow(session));
        }

        SessionsItemsControl.ItemsSource = _rows;
    }

    private void OnAttachClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not DetachedSessionRow row)
        {
            return;
        }

        _shell.AttachDetachedDaemonSession(row.Session);
        _rows.Remove(row);
        if (_rows.Count == 0)
        {
            Close();
        }
    }

    private async void OnKillClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not DetachedSessionRow row)
        {
            return;
        }

        if (sender is UIElement btn)
        {
            btn.IsEnabled = false;
        }

        await _shell.KillDetachedDaemonSessionAsync(row.Session.SessionKey);
        _rows.Remove(row);
        if (_rows.Count == 0)
        {
            Close();
        }
    }

    private async void OnKillAllClick(object sender, RoutedEventArgs e)
    {
        KillAllButton.IsEnabled = false;
        var toKill = _rows.ToList();
        foreach (var row in toKill)
        {
            await _shell.KillDetachedDaemonSessionAsync(row.Session.SessionKey);
            _rows.Remove(row);
        }

        Close();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }
}
