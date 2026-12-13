using System;
using System.Collections.Concurrent;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CleanApp;

public sealed partial class FileDocumentIcon : UserControl
{
    private static readonly ConcurrentDictionary<string, (string Label, double FontSize)> MetricsCache =
        new(StringComparer.Ordinal);

    public static readonly DependencyProperty ExtensionProperty = DependencyProperty.Register(
        nameof(Extension),
        typeof(string),
        typeof(FileDocumentIcon),
        new PropertyMetadata("", OnExtensionChanged));

    private string _renderedKey = "\0";

    public FileDocumentIcon()
    {
        InitializeComponent();
    }

    public string Extension
    {
        get => (string)GetValue(ExtensionProperty);
        set => SetValue(ExtensionProperty, value);
    }

    private static void OnExtensionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FileDocumentIcon icon)
            icon.ApplyExtension(e.NewValue as string ?? "");
    }

    private void ApplyExtension(string raw)
    {
        if (string.Equals(_renderedKey, raw, StringComparison.Ordinal)) return;
        _renderedKey = raw;

        var (label, fontSize) = MetricsCache.GetOrAdd(raw, static key =>
        {
            string trimmed = key.Trim();
            if (trimmed.Length == 0 || trimmed == ".")
                return ("", 12.0);

            if (!trimmed.StartsWith('.'))
                trimmed = "." + trimmed;

            string lower = trimmed.ToLowerInvariant();
            double size = lower.Length switch
            {
                <= 3 => 14.5,
                4 => 12.8,
                5 => 10.8,
                6 => 9.5,
                _ => 8.4
            };
            return (lower, size);
        });

        if (label.Length == 0)
        {
            ExtText.Text = "";
            ExtText.Visibility = Visibility.Collapsed;
        }
        else
        {
            ExtText.Text = label;
            ExtText.FontSize = fontSize;
            ExtText.Visibility = Visibility.Visible;
        }
    }
}
