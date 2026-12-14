using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Data.Converters;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Zapret.Core;

namespace Zapret.Desktop;

public static class Tone
{
    public static readonly AttachedProperty<string?> ForegroundProperty =
        AvaloniaProperty.RegisterAttached<AvaloniaObject, string?>("Foreground", typeof(Tone));

    public static readonly AttachedProperty<string?> BackgroundProperty =
        AvaloniaProperty.RegisterAttached<AvaloniaObject, string?>("Background", typeof(Tone));

    static Tone()
    {
        ForegroundProperty.Changed.AddClassHandler<AvaloniaObject>((target, change) =>
        {
            var token = MapToken(change.NewValue as string);
            if (token is null) return;
            var binding = new DynamicResourceExtension("Engineering." + token);
            switch (target)
            {
                case TextBlock:
                    target.Bind(TextBlock.ForegroundProperty, binding);
                    break;
                case TemplatedControl:
                    target.Bind(TemplatedControl.ForegroundProperty, binding);
                    break;
                case Shape:
                    target.Bind(Shape.FillProperty, binding);
                    break;
            }
        });

        BackgroundProperty.Changed.AddClassHandler<AvaloniaObject>((target, change) =>
        {
            var token = MapToken(change.NewValue as string);
            if (token is null) return;
            var binding = new DynamicResourceExtension("Engineering." + token);
            switch (target)
            {
                case Border:
                    target.Bind(Border.BackgroundProperty, binding);
                    break;
                case TemplatedControl:
                    target.Bind(TemplatedControl.BackgroundProperty, binding);
                    break;
                case Panel:
                    target.Bind(Panel.BackgroundProperty, binding);
                    break;
            }
        });
    }

    public static string? GetForeground(AvaloniaObject obj) => obj.GetValue(ForegroundProperty);
    public static void SetForeground(AvaloniaObject obj, string? value) => obj.SetValue(ForegroundProperty, value);

    public static string? GetBackground(AvaloniaObject obj) => obj.GetValue(BackgroundProperty);
    public static void SetBackground(AvaloniaObject obj, string? value) => obj.SetValue(BackgroundProperty, value);

    private static string? MapToken(string? key) => key switch
    {
        null or "" => null,
        "muted" => "secondary",
        _ => key
    };
}

public static class GridLayout
{
    public static readonly AttachedProperty<string?> ColumnsProperty =
        AvaloniaProperty.RegisterAttached<Grid, string?>("Columns", typeof(GridLayout));

    static GridLayout()
    {
        ColumnsProperty.Changed.AddClassHandler<Grid>((grid, change) =>
        {
            if (change.NewValue is string spec && !string.IsNullOrWhiteSpace(spec))
                grid.ColumnDefinitions = new ColumnDefinitions(spec);
        });
    }

    public static string? GetColumns(Grid grid) => grid.GetValue(ColumnsProperty);
    public static void SetColumns(Grid grid, string? value) => grid.SetValue(ColumnsProperty, value);
}

public sealed class GameFilterModeConverter : IValueConverter
{
    public static readonly GameFilterModeConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        GameFilterMode.Disabled => "Выключен",
        GameFilterMode.All => "TCP и UDP",
        GameFilterMode.Tcp => "Только TCP",
        GameFilterMode.Udp => "Только UDP",
        _ => "Неизвестно"
    };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class IpSetModeConverter : IValueConverter
{
    public static readonly IpSetModeConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        IpSetMode.None => "Не проверять IP-адреса",
        IpSetMode.Loaded => "Только адреса из списка",
        IpSetMode.Any => "Все IP-адреса",
        _ => "Неизвестно"
    };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class YoutubeWsModeConverter : IValueConverter
{
    public static readonly YoutubeWsModeConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        YoutubeWsMode.Disabled => "Отключён",
        YoutubeWsMode.WsDisorder => "ws-disorder (по умолчанию)",
        YoutubeWsMode.WsDisorder2 => "ws-disorder2",
        YoutubeWsMode.WsFake => "ws-fake",
        _ => "Неизвестно"
    };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class BackupDisplayConverter : IValueConverter
{
    public static readonly BackupDisplayConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is UserDataBackupInfo backup
            ? $"{backup.CreatedAt.ToLocalTime():g} · {backup.Reason} · {backup.SizeBytes / 1024d:N1} КБ"
            : "Резервных копий пока нет";

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class HistoryDisplayConverter : IValueConverter
{
    public static readonly HistoryDisplayConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is StrategyHistoryEntry entry
            ? $"{entry.CreatedAt.ToLocalTime():g} · {(entry.Cancelled ? "прерван" : "завершён")} · {entry.BestStrategy ?? "без рекомендации"}"
            : "История пока пуста";

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class ExpandedChevronTransformConverter : IValueConverter
{
    public static readonly ExpandedChevronTransformConverter Instance = new();
    private static readonly RotateTransform Collapsed = new(0);
    private static readonly RotateTransform Expanded = new(180);

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Expanded : Collapsed;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class DiagnosticIconConverter : IValueConverter
{
    public static readonly DiagnosticIconConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? FluentIcons.CheckmarkCircle : FluentIcons.DismissCircle;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class DiagnosticToneConverter : IValueConverter
{
    public static readonly DiagnosticToneConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? "good" : "bad";

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class DiagnosticHasSolutionConverter : IValueConverter
{
    public static readonly DiagnosticHasSolutionConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is false;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class DiagnosticSolutionTextConverter : IValueConverter
{
    public static readonly DiagnosticSolutionTextConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string solution ? "Что делать: " + solution : "";

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class ByteCountConverter : IValueConverter
{
    public static readonly ByteCountConverter Instance = new();

    public static string Format(long value) =>
        value < 1024 ? $"{value} Б" : value < 1048576 ? $"{value / 1024d:F1} КБ" : $"{value / 1048576d:F1} МБ";

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is long bytes ? Format(bytes) : "0 Б";

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class StrategyDisplayNameConverter : IValueConverter
{
    public static readonly StrategyDisplayNameConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is ZapretStrategy strategy ? strategy.DisplayName : "Выберите стратегию";

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
