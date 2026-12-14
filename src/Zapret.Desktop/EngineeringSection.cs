using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Metadata;

namespace Zapret.Desktop;

/// <summary>Shared section frame, including the registration marks used throughout the application.</summary>
public sealed class EngineeringSection : Border
{
    public static readonly StyledProperty<IBrush?> NodeBrushProperty =
        AvaloniaProperty.Register<EngineeringSection, IBrush?>(nameof(NodeBrush), Brushes.Gray);

    public static readonly StyledProperty<Control?> SectionContentProperty =
        AvaloniaProperty.Register<EngineeringSection, Control?>(nameof(SectionContent));

    public static readonly StyledProperty<Thickness> SectionPaddingProperty =
        AvaloniaProperty.Register<EngineeringSection, Thickness>(nameof(SectionPadding), new Thickness(EngineeringTheme.SectionPadding));

    private readonly Border innerBorder;
    private readonly RegistrationMarks marks;

    public IBrush? NodeBrush
    {
        get => GetValue(NodeBrushProperty);
        set => SetValue(NodeBrushProperty, value);
    }

    [Content]
    public Control? SectionContent
    {
        get => GetValue(SectionContentProperty);
        set => SetValue(SectionContentProperty, value);
    }

    public Thickness SectionPadding
    {
        get => GetValue(SectionPaddingProperty);
        set => SetValue(SectionPaddingProperty, value);
    }

    public EngineeringSection()
    {
        innerBorder = new Border { Padding = SectionPadding };
        marks = new RegistrationMarks(this) { IsHitTestVisible = false };
        var grid = new Grid();
        grid.Children.Add(innerBorder);
        grid.Children.Add(marks);
        Child = grid;
    }

    public EngineeringSection(Control content, Thickness padding) : this()
    {
        SectionContent = content;
        SectionPadding = padding;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SectionContentProperty)
            innerBorder.Child = change.GetNewValue<Control?>();
        else if (change.Property == SectionPaddingProperty)
            innerBorder.Padding = change.GetNewValue<Thickness>();
        else if (change.Property == NodeBrushProperty || change.Property == BorderBrushProperty)
            marks.InvalidateVisual();
    }

    private sealed class RegistrationMarks(EngineeringSection owner) : Control
    {
        public override void Render(DrawingContext context)
        {
            var pen = new Pen(owner.BorderBrush, 1);
            foreach (var x in new[] { -0.5, Bounds.Width + 0.5 })
            foreach (var y in new[] { -0.5, Bounds.Height + 0.5 })
            {
                context.DrawLine(pen, new Point(x - 3, y), new Point(x + 3, y));
                context.DrawLine(pen, new Point(x, y - 3), new Point(x, y + 3));
                context.DrawRectangle(owner.NodeBrush, null, new Rect(x - 1, y - 1, 2, 2));
            }
        }
    }
}
