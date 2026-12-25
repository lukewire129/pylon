using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Pylon.Core.Scratch;

namespace Pylon.Windows;

public sealed record ScratchPinDialogResult(string Name, bool DailyMemoryCleanup, string DailyMemoryCleanupAt);

public sealed record ScratchDailyCleanupDialogResult(bool Enabled, string At);

public partial class ScratchNameDialogWindow : Window
{
    private readonly bool _dailyCleanupVisible;
    private readonly bool _nameRequired;

    private ScratchNameDialogWindow(
        Window owner,
        string initialName,
        string windowTitle,
        string heading,
        string confirmLabel,
        bool showDailyCleanup,
        bool dailyCleanupEnabled,
        string dailyCleanupAt,
        string? lastCleanupStatus,
        bool nameRequired,
        string? agent = null)
    {
        InitializeComponent();
        Owner = owner;
        OwnedWindowPositioner.MatchOwnerBounds(this, owner);
        Title = windowTitle;
        HeadingTextBlock.Text = heading;
        ConfirmButton.Content = confirmLabel;
        NameTextBox.Text = initialName;
        _dailyCleanupVisible = showDailyCleanup;
        _nameRequired = nameRequired;
        if (showDailyCleanup)
        {
            DailyCleanupPanel.Visibility = Visibility.Visible;
            DailyCleanupCheckBox.IsChecked = dailyCleanupEnabled;
            DailyCleanupTimeTextBox.Text = DailyMemoryCleanup.NormalizeTime(dailyCleanupAt);
            DailyCleanupTimeTextBox.IsEnabled = dailyCleanupEnabled;
            if (!string.IsNullOrWhiteSpace(lastCleanupStatus))
            {
                LastCleanupTextBlock.Text = lastCleanupStatus;
                LastCleanupTextBlock.Visibility = Visibility.Visible;
            }

            if (!DailyMemoryCleanup.IsSupportedAgent(agent))
            {
                AgentWarningTextBlock.Text = $"이 봇의 에이전트({agent})는 화면 없는 실행을 지원하지 않습니다. 켜도 정리 시각에 실패로 기록됩니다.";
                AgentWarningTextBlock.Visibility = Visibility.Visible;
            }
        }

        if (!nameRequired)
        {
            NameLabelTextBlock.Visibility = Visibility.Collapsed;
            NameTextBox.Visibility = Visibility.Collapsed;
        }

        UpdateConfirmButtonState();
        Loaded += (_, _) =>
        {
            if (_nameRequired)
            {
                NameTextBox.Focus();
                NameTextBox.SelectAll();
            }
            else
            {
                DailyCleanupCheckBox.Focus();
            }
        };
    }

    /// <summary>Returns pin settings, or null when cancelled or left empty. Daily cleanup defaults to off.</summary>
    public static ScratchPinDialogResult? Ask(Window? owner, string initialName, string? agent = null)
    {
        if (owner is null)
        {
            return null;
        }

        var dialog = new ScratchNameDialogWindow(
            owner,
            initialName,
            "낙서 고정",
            "낙서 고정하고 이름 붙이기",
            "고정",
            showDailyCleanup: true,
            dailyCleanupEnabled: false,
            dailyCleanupAt: DailyMemoryCleanup.DefaultTime,
            lastCleanupStatus: null,
            nameRequired: true,
            agent: agent);
        return dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.NameTextBox.Text)
            ? dialog.ReadPinResult()
            : null;
    }

    /// <summary>Returns the trimmed new name for an already-pinned scratch pad, or null when cancelled or left empty.</summary>
    public static string? AskRename(Window? owner, string currentName)
        => ShowNameOnly(owner, currentName, "낙서 이름 변경", "고정된 낙서 이름 변경", "변경");

    /// <summary>Lets the user turn daily memory cleanup on or off and change its time for a pinned bot.</summary>
    public static ScratchDailyCleanupDialogResult? AskDailyCleanup(
        Window? owner,
        bool enabled,
        string at,
        string? lastCleanupStatus,
        string? agent = null)
    {
        if (owner is null)
        {
            return null;
        }

        var dialog = new ScratchNameDialogWindow(
            owner,
            string.Empty,
            "매일 기억 정리",
            "매일 기억 정리",
            "저장",
            showDailyCleanup: true,
            dailyCleanupEnabled: enabled,
            dailyCleanupAt: at,
            lastCleanupStatus: lastCleanupStatus,
            nameRequired: false,
            agent: agent);
        return dialog.ShowDialog() == true ? dialog.ReadCleanupResult() : null;
    }

    /// <summary>Returns the trimmed new alias for a terminal pane (addressable as project/pane), or null when cancelled.</summary>
    public static string? AskPaneName(Window? owner, string currentName)
        => ShowNameOnly(owner, currentName, "패널 이름 변경", "패널 이름 지정 (예: review, api)", "저장");

    private static string? ShowNameOnly(
        Window? owner,
        string initialName,
        string windowTitle,
        string heading,
        string confirmLabel)
    {
        if (owner is null)
        {
            return null;
        }

        var dialog = new ScratchNameDialogWindow(
            owner,
            initialName,
            windowTitle,
            heading,
            confirmLabel,
            showDailyCleanup: false,
            dailyCleanupEnabled: false,
            dailyCleanupAt: DailyMemoryCleanup.DefaultTime,
            lastCleanupStatus: null,
            nameRequired: true);
        return dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.NameTextBox.Text)
            ? dialog.NameTextBox.Text.Trim()
            : null;
    }

    private ScratchPinDialogResult ReadPinResult()
    {
        var cleanup = ReadCleanupResult();
        return new ScratchPinDialogResult(NameTextBox.Text.Trim(), cleanup.Enabled, cleanup.At);
    }

    private ScratchDailyCleanupDialogResult ReadCleanupResult()
    {
        var enabled = DailyCleanupCheckBox.IsChecked == true;
        var at = DailyMemoryCleanup.TryParseTime(DailyCleanupTimeTextBox.Text, out var normalized)
            ? normalized
            : DailyMemoryCleanup.DefaultTime;
        return new ScratchDailyCleanupDialogResult(enabled, at);
    }

    private void UpdateConfirmButtonState()
    {
        var nameOk = !_nameRequired || !string.IsNullOrWhiteSpace(NameTextBox.Text);
        var timeOk = !_dailyCleanupVisible
                     || DailyCleanupCheckBox.IsChecked != true
                     || DailyMemoryCleanup.TryParseTime(DailyCleanupTimeTextBox.Text, out _);
        TimeErrorTextBlock.Visibility = _dailyCleanupVisible
                                       && DailyCleanupCheckBox.IsChecked == true
                                       && !timeOk
            ? Visibility.Visible
            : Visibility.Collapsed;
        ConfirmButton.IsEnabled = nameOk && timeOk;
    }

    private void OnNameTextChanged(object sender, TextChangedEventArgs e) => UpdateConfirmButtonState();

    private void OnDailyCleanupTimeChanged(object sender, TextChangedEventArgs e) => UpdateConfirmButtonState();

    private void OnDailyCleanupChanged(object sender, RoutedEventArgs e)
    {
        DailyCleanupTimeTextBox.IsEnabled = DailyCleanupCheckBox.IsChecked == true;
        if (DailyCleanupCheckBox.IsChecked == true && string.IsNullOrWhiteSpace(DailyCleanupTimeTextBox.Text))
        {
            DailyCleanupTimeTextBox.Text = DailyMemoryCleanup.DefaultTime;
        }

        UpdateConfirmButtonState();
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (ConfirmButton.IsEnabled)
        {
            DialogResult = true;
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            if (ConfirmButton.IsEnabled)
            {
                DialogResult = true;
            }

            e.Handled = true;
        }
    }
}
