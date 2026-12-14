using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Zapret.Desktop;

public sealed class ActionButton : Button
{
    public static readonly StyledProperty<bool> IsBusyProperty =
        AvaloniaProperty.Register<ActionButton, bool>(nameof(IsBusy));

    private NavigationMethod lastFocusMethod;
    private bool hadFocusBeforeDisable;
    private NavigationMethod focusMethodBeforeDisable;
    private bool restoreFocusOnIdle;
    private NavigationMethod restoreFocusMethod;

    public bool IsBusy { get => GetValue(IsBusyProperty); set => SetValue(IsBusyProperty, value); }
    protected override Type StyleKeyOverride => typeof(Button);
    protected override bool IsEnabledCore => base.IsEnabledCore && !IsBusy;

    static ActionButton()
    {
        ClickEvent.AddClassHandler<ActionButton>((button, e) =>
        {
            if (!button.IsEffectivelyEnabled || button.IsBusy)
                e.Handled = true;
        });
    }

    public ActionButton()
    {

        ContentTemplate = new FuncDataTemplate<object>((value, _) =>
        {
            var row = new StackPanel { Name = "ActionContent", Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Bind(HorizontalAlignmentProperty, new Binding(nameof(HorizontalContentAlignment)) { Source = this });
            row.Bind(VerticalAlignmentProperty, new Binding(nameof(VerticalContentAlignment)) { Source = this });
            var spinner = new LoadingSpinner();
            spinner.Bind(IsVisibleProperty, new Binding(nameof(IsBusy)) { Source = this });
            spinner.Bind(LoadingSpinner.ForegroundProperty, new Binding(nameof(Foreground)) { Source = this });
            row.Children.Add(spinner);
            Control content;
            if (value is string label)
            {
                var text = new TextBlock
                {
                    Name = "ActionLabel",
                    Text = label,
                    TextAlignment = TextAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    LineHeight = EngineeringTheme.ControlLineHeight
                };
                text.Bind(TextBlock.FontFamilyProperty, new Binding(nameof(FontFamily)) { Source = this });
                text.Bind(TextBlock.FontSizeProperty, new Binding(nameof(FontSize)) { Source = this });
                text.Bind(TextBlock.FontWeightProperty, new Binding(nameof(FontWeight)) { Source = this });
                content = text;
            }
            else
            {
                content = new ContentControl
                {
                    Content = value,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center
                };
                // Icon-only actions show the spinner instead of squeezing both into a square button.
                content.Bind(IsVisibleProperty, new Binding("!IsBusy") { Source = this });
            }
            row.Children.Add(content);
            row.DetachedFromVisualTree += (_, _) =>
            {
                if (content is ContentControl cc)
                    cc.Content = null;
            };
            return row;
        });
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        lastFocusMethod = e.NavigationMethod;
        hadFocusBeforeDisable = false;
        restoreFocusOnIdle = false;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == IsEnabledProperty)
        {
            if (!change.GetNewValue<bool>() && (IsFocused || IsKeyboardFocusWithin))
            {
                hadFocusBeforeDisable = true;
                focusMethodBeforeDisable = lastFocusMethod;
            }
            else if (change.GetNewValue<bool>())
            {
                hadFocusBeforeDisable = false;
            }
        }
        else if (change.Property == IsBusyProperty)
        {
            var busy = change.GetNewValue<bool>();
            if (busy)
            {
                if (IsFocused || IsKeyboardFocusWithin)
                {
                    restoreFocusOnIdle = true;
                    restoreFocusMethod = lastFocusMethod;
                }
                else if (hadFocusBeforeDisable)
                {
                    restoreFocusOnIdle = true;
                    restoreFocusMethod = focusMethodBeforeDisable;
                }
                hadFocusBeforeDisable = false;
            }
        }

        base.OnPropertyChanged(change);

        if (change.Property == ContentProperty && Content is string label)
            AutomationProperties.SetName(this, label);

        if (change.Property == IsBusyProperty)
        {
            UpdateIsEffectivelyEnabled();
            AutomationProperties.SetHelpText(this, IsBusy ? "Действие выполняется" : null);
            if (!IsBusy) TryRestoreFocus();
        }
        else if (change.Property == IsEnabledProperty && change.GetNewValue<bool>() && !IsBusy)
        {
            TryRestoreFocus();
        }
    }

    private void TryRestoreFocus()
    {
        if (!restoreFocusOnIdle || IsBusy || !this.IsAttachedToVisualTree() || !IsEffectivelyVisible || !IsEffectivelyEnabled) return;
        restoreFocusOnIdle = false;
        var topLevel = TopLevel.GetTopLevel(this);
        var focused = topLevel?.FocusManager?.GetFocusedElement();
        if (focused is null || ReferenceEquals(focused, topLevel))
            Focus(restoreFocusMethod);
    }
}
