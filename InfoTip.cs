using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace CrispHaze;

// A small "i" button. Clicking it shows the explanation in a popup, so helper text
// does not have to sit on the page. Usable from XAML: <local:InfoTip Text="…" />
public sealed partial class InfoTip : Button
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(InfoTip), new PropertyMetadata("", (d, e) => ((InfoTip)d).Update((string)e.NewValue)));

    private readonly TextBlock _body = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 320, FontSize = 13, IsTextSelectionEnabled = true };

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public InfoTip()
    {
        Content = new FontIcon { Glyph = "", FontSize = 13 };
        Padding = new Thickness(5);
        MinWidth = 0;
        MinHeight = 0;
        Width = 26;
        Height = 26;
        CornerRadius = new CornerRadius(13);
        Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
        BorderThickness = new Thickness(0);
        VerticalAlignment = VerticalAlignment.Center;
        Foreground = ThemeBrushes.Get("TextFillColorSecondaryBrush");
        IsTabStop = true;
        Flyout = new Flyout { Content = _body, Placement = FlyoutPlacementMode.Bottom };
        AutomationProperties.SetName(this, "More information");
        Loaded += (_, _) => Foreground = ThemeBrushes.Get("TextFillColorSecondaryBrush");
    }

    public InfoTip(string text) : this() => Text = text;

    private void Update(string text)
    {
        _body.Text = text;
        AutomationProperties.SetHelpText(this, text);
        ToolTipService.SetToolTip(this, "More information");
    }
}
