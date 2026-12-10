using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Grove.Core.Core.Domain;
using Grove.Core.ViewModels.Features.Workspace;
using Wpf.Ui.Controls;

namespace Grove.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        if (Invert)
        {
            flag = !flag;
        }

        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var visible = value is Visibility v && v == Visibility.Visible;
        return Invert ? !visible : visible;
    }
}

public sealed class StringNullOrEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is null)
        {
            return Visibility.Collapsed;
        }

        if (value is string text)
        {
            return string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        return Visibility.Visible;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

public sealed class StatusToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var resourceKey = value switch
        {
            WorkStatus.InProgress => "StatusInfoBrush",
            WorkStatus.PendingApproval => "StatusWarningBrush",
            WorkStatus.Completed => "StatusSuccessBrush",
            WorkStatus.Planned => "TextMutedBrush",
            BotStatus.Working => "StatusInfoBrush",
            BotStatus.WaitingApproval => "StatusWarningBrush",
            BotStatus.Idle => "StatusSuccessBrush",
            BotStatus.Offline => "TextMutedBrush",
            WorktreeRunStatus.Running => "StatusInfoBrush",
            WorktreeRunStatus.Waiting => "StatusWarningBrush",
            WorktreeRunStatus.Completed => "StatusSuccessBrush",
            WorktreeRunStatus.Failed => "StatusDangerBrush",
            WorktreeRunStatus.Idle => "TextMutedBrush",
            _ => "TextMutedBrush"
        };

        return Application.Current.TryFindResource(resourceKey) ?? Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

public sealed class DiffKindToBackgroundConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var resourceKey = value switch
        {
            DiffLineKind.Inserted => "DiffInsertedBgBrush",
            DiffLineKind.Deleted => "DiffDeletedBgBrush",
            DiffLineKind.Modified => "DiffModifiedBgBrush",
            DiffLineKind.Imaginary => "DiffImaginaryBgBrush",
            _ => "TransparentBrush"
        };

        return Application.Current.TryFindResource(resourceKey) ?? Brushes.Transparent;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

public sealed class TabKindToSymbolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value switch
        {
            WorkspaceTabKind.TicketGraph => SymbolRegular.Share24,
            WorkspaceTabKind.WorkflowProcess => SymbolRegular.Organization20,
            WorkspaceTabKind.AgentTerminal => SymbolRegular.Bot24,
            WorkspaceTabKind.PowerShellTerminal => SymbolRegular.WindowConsole20,
            WorkspaceTabKind.CodeViewer => SymbolRegular.Code24,
            WorkspaceTabKind.MarkdownViewer => SymbolRegular.DocumentText24,
            WorkspaceTabKind.GitDiff => SymbolRegular.BranchCompare24,
            _ => SymbolRegular.Document24
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

public sealed class AgentTypeToDisplayConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is AgentType agentType
            ? AgentTypeMetadata.ToBadgeText(agentType)
            : string.Empty;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

public sealed class BotRolePresetToDisplayConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is BotRolePreset preset
            ? BotRolePresetMetadata.ToDisplayName(preset)
            : string.Empty;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

public sealed class ThemeToSymbolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var isDark = value is bool b && b;
        return isDark ? SymbolRegular.WeatherSunny20 : SymbolRegular.WeatherMoon20;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

public sealed class BoolToChevronConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var isExpanded = value is bool b && b;
        return isExpanded ? SymbolRegular.ChevronDown16 : SymbolRegular.ChevronRight16;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

public sealed class ReferenceEqualityToVisibilityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is null || values[1] is null)
        {
            return Visibility.Hidden;
        }

        return ReferenceEquals(values[0], values[1]) ? Visibility.Visible : Visibility.Hidden;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

public sealed class ReferenceEqualityToZIndexConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is null || values[1] is null)
        {
            return 0;
        }

        return ReferenceEquals(values[0], values[1]) ? 1 : 0;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
