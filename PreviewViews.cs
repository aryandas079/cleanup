using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace CrispHaze;

/// <summary>Reads just enough of a file to preview it, and says when it is not text at all.</summary>
internal static class TextPreviewReader
{
    public const int MaxBytes = 768 * 1024;

    /// <returns>Null when the file looks binary.</returns>
    public static (string Text, bool Truncated)? Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[(int)Math.Min(MaxBytes, Math.Max(stream.Length, 4096))];
        int length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        bool truncated = length == MaxBytes && stream.Length > MaxBytes;

        Encoding encoding = Encoding.UTF8;
        int skip = 0;
        if (length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF) skip = 3;
        else if (length >= 2 && buffer[0] == 0xFF && buffer[1] == 0xFE) (encoding, skip) = (Encoding.Unicode, 2);
        else if (length >= 2 && buffer[0] == 0xFE && buffer[1] == 0xFF) (encoding, skip) = (Encoding.BigEndianUnicode, 2);
        else if (Array.IndexOf(buffer, (byte)0, 0, Math.Min(length, 8192)) >= 0) return null;

        var text = encoding.GetString(buffer, skip, length - skip).ReplaceLineEndings("\n");
        // Binary data without zero bytes still shows up as control characters and decoding errors.
        int sample = Math.Min(text.Length, 4096), odd = 0;
        for (int i = 0; i < sample; i++)
            if (text[i] == '�' || char.IsControl(text[i]) && text[i] is not ('\n' or '\t' or '\f' or '\u001b')) odd++;
        if (sample > 0 && odd * 10 > sample) return null;
        return (text, truncated);
    }
}

/// <summary>GitHub's Light and Dark colors. High contrast uses the person's own Windows colors instead.</summary>
internal sealed class PreviewPalette
{
    public required Brush Background { get; init; }
    public required Brush Text { get; init; }
    public required Brush Muted { get; init; }
    public required Brush Panel { get; init; }
    public required Brush Border { get; init; }
    public required Brush Link { get; init; }
    public required Dictionary<TokenKind, Brush> Tokens { get; init; }

    public Brush For(TokenKind kind) => Tokens.TryGetValue(kind, out var brush) ? brush : Text;

    public static PreviewPalette Current()
    {
        if (ThemeBrushes.HighContrast)
        {
            var window = ThemeBrushes.Get("SystemColorWindowColorBrush");
            var text = ThemeBrushes.Get("SystemColorWindowTextColorBrush");
            var link = ThemeBrushes.Get("SystemColorHotlightColorBrush");
            return new PreviewPalette { Background = window, Text = text, Muted = text, Panel = window, Border = text, Link = link, Tokens = [] };
        }

        bool dark = ThemeBrushes.ActualTheme == ElementTheme.Dark;
        static Brush Hex(uint rgb) => new SolidColorBrush(Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        Brush Pick(uint light, uint darkValue) => Hex(dark ? darkValue : light);
        return new PreviewPalette
        {
            Background = Pick(0xFFFFFF, 0x0D1117),
            Text = Pick(0x1F2328, 0xE6EDF3),
            Muted = Pick(0x59636E, 0x9198A1),
            Panel = Pick(0xF6F8FA, 0x151B23),
            Border = Pick(0xD1D9E0, 0x3D444D),
            Link = Pick(0x0969DA, 0x4493F8),
            Tokens = new()
            {
                [TokenKind.Comment] = Pick(0x59636E, 0x9198A1),
                [TokenKind.Keyword] = Pick(0xCF222E, 0xFF7B72),
                [TokenKind.String] = Pick(0x0A3069, 0xA5D6FF),
                [TokenKind.Constant] = Pick(0x0550AE, 0x79C0FF),
                [TokenKind.Function] = Pick(0x6639BA, 0xD2A8FF),
                [TokenKind.Type] = Pick(0x953800, 0xFFA657),
                [TokenKind.Tag] = Pick(0x116329, 0x7EE787),
                [TokenKind.Attribute] = Pick(0x0550AE, 0x79C0FF),
                [TokenKind.Variable] = Pick(0x953800, 0xFFA657),
                [TokenKind.Inserted] = Pick(0x116329, 0x7EE787),
                [TokenKind.Deleted] = Pick(0x82071E, 0xFFA198),
            }
        };
    }
}

/// <summary>Builds the code and Markdown previews. Content is added in small batches so big files never freeze the window.</summary>
internal static class PreviewViews
{
    private const int MaxLines = 4000, LinesPerBlock = 80, MaxLineLength = 2000;
    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas");

    public static FrameworkElement Code(string fileName, List<List<CodeToken>> lines, bool truncated, PreviewPalette palette, Func<bool> stillWanted)
    {
        var stack = new StackPanel { Padding = new Thickness(16, 12, 24, 16) };
        int shown = Math.Min(lines.Count, MaxLines);
        var note = truncated || lines.Count > MaxLines
            ? $"Showing the first {shown:N0} lines. Open the file to see the rest."
            : null;

        int next = 0;
        void AddBlock()
        {
            if (next >= shown || !stillWanted())
            {
                if (note != null && next >= shown) stack.Children.Add(Label(note, palette.Muted, 13));
                return;
            }
            int count = Math.Min(LinesPerBlock, shown - next);
            stack.Children.Add(CodeBlockRow(lines, next, count, palette, numbered: true));
            next += count;
            stack.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, AddBlock);
        }
        AddBlock();

        var scroll = new ScrollViewer
        {
            Content = stack, IsTabStop = true,
            HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        var count = truncated ? $"{lines.Count:N0}+ lines" : $"{lines.Count:N0} {(lines.Count == 1 ? "line" : "lines")}";
        var detail = $"{SyntaxHighlighter.LanguageName(fileName)}  ·  {count}";
        return Framed(fileName, detail, scroll, palette);
    }

    private static Grid CodeBlockRow(List<List<CodeToken>> lines, int first, int count, PreviewPalette palette, bool numbered)
    {
        TextBlock Column() => new()
        {
            FontFamily = Mono, FontSize = 13, LineHeight = 20, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextWrapping = TextWrapping.NoWrap, Foreground = palette.Text
        };

        var code = Column();
        code.IsTextSelectionEnabled = true;
        for (int i = first; i < first + count; i++)
        {
            if (i > first) code.Inlines.Add(new LineBreak());
            int length = 0;
            foreach (var token in lines[i])
            {
                var text = token.Text.Replace("\t", "    ");
                if (length + text.Length > MaxLineLength) text = text[..Math.Max(0, MaxLineLength - length)] + " …";
                code.Inlines.Add(new Run { Text = text, Foreground = palette.For(token.Kind) });
                length += text.Length;
                if (length >= MaxLineLength) break;
            }
        }

        var row = new Grid { ColumnSpacing = 16 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (numbered)
        {
            var numbers = Column();
            numbers.Width = 44;
            numbers.TextAlignment = TextAlignment.Right;
            numbers.Foreground = palette.Muted;
            numbers.Text = string.Join("\n", Enumerable.Range(first + 1, count));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(numbers, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            row.Children.Add(numbers);
        }
        Grid.SetColumn(code, 1);
        row.Children.Add(code);
        return row;
    }

    // Header with the file name, then the content, on the theme's background.
    private static Grid Framed(string fileName, string detail, FrameworkElement content, PreviewPalette palette)
    {
        var grid = new Grid { Background = palette.Background };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var title = Label(fileName, palette.Text, 14);
        title.FontWeight = FontWeights.SemiBold;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.TextWrapping = TextWrapping.NoWrap;
        var header = new Grid { ColumnSpacing = 12, Padding = new Thickness(20, 14, 64, 14) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var meta = Label(detail, palette.Muted, 12);
        meta.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(meta, 1);
        header.Children.Add(title);
        header.Children.Add(meta);

        var line = new Border { BorderBrush = palette.Border, BorderThickness = new Thickness(0, 0, 0, 1), Child = header };
        Grid.SetRow(content, 1);
        grid.Children.Add(line);
        grid.Children.Add(content);
        return grid;
    }

    private static TextBlock Label(string text, Brush brush, double size) =>
        new() { Text = text, Foreground = brush, FontSize = size, TextWrapping = TextWrapping.Wrap };

    // ---- Markdown ----

    public static FrameworkElement Markdown(string fileName, string folder, string text, bool truncated, PreviewPalette palette, Func<bool> stillWanted)
    {
        var page = new StackPanel { Spacing = 12, Padding = new Thickness(32, 24, 32, 32) };
        var blocks = new Queue<Func<FrameworkElement>>(MarkdownBlocks(text, folder, palette));
        if (truncated) blocks.Enqueue(() => Label("The rest of this file is not shown. Open it to see everything.", palette.Muted, 13));

        void AddSome()
        {
            if (!stillWanted()) return;
            for (int i = 0; i < 30 && blocks.Count > 0; i++)
            {
                var build = blocks.Dequeue();
                try { page.Children.Add(build()); }
                catch (Exception e) when (e is ArgumentException or System.Runtime.InteropServices.COMException) { AppLog.Error(e, "Markdown preview"); }
            }
            if (blocks.Count > 0) page.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, AddSome);
        }
        AddSome();

        var scroll = new ScrollViewer { Content = page, IsTabStop = true, HorizontalScrollMode = ScrollMode.Disabled };
        // MaxWidth alone lets wide content push past the window, so the column gets an explicit width.
        page.HorizontalAlignment = HorizontalAlignment.Center;
        scroll.SizeChanged += (_, e) => page.Width = Math.Min(900, e.NewSize.Width);
        return Framed(fileName, "Markdown", scroll, palette);
    }

    private static readonly Regex ImageOnly = new(@"^!\[(?<alt>[^\]]*)\]\((?<src>[^)\s]+)[^)]*\)$", RegexOptions.Compiled);
    private static readonly Regex ListItem = new(@"^(\s*)([-*+]|\d{1,4}[.)])\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex TableRule = new(@"^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?\s*$", RegexOptions.Compiled);
    private static readonly Regex Rule = new(@"^\s*([-*_])(\s*\1){2,}\s*$", RegexOptions.Compiled);

    private static IEnumerable<Func<FrameworkElement>> MarkdownBlocks(string text, string folder, PreviewPalette palette)
    {
        // HTML comments are never shown by Markdown renderers.
        text = Regex.Replace(text, "<!--.*?-->", "", RegexOptions.Singleline, TimeSpan.FromSeconds(1));
        var lines = text.Split('\n');
        int i = 0;

        // Front matter between two "---" lines.
        if (lines.Length > 2 && lines[0].Trim() == "---")
        {
            int end = Array.FindIndex(lines, 1, l => l.Trim() == "---");
            if (end > 0)
            {
                var front = string.Join("\n", lines[1..end]);
                yield return () => Fence(front, "yml", palette);
                i = end + 1;
            }
        }

        var paragraph = new List<string>();
        Func<FrameworkElement>? Flush()
        {
            if (paragraph.Count == 0) return null;
            var joined = paragraph.Aggregate("", (all, line) =>
                all + (all.Length == 0 || all.EndsWith('\n') ? "" : " ") + (line.EndsWith("  ") || line.EndsWith('\\') ? line.TrimEnd(' ', '\\') + "\n" : line.Trim()));
            paragraph.Clear();
            return () => Prose(joined, palette, folder, 14.5);
        }

        for (; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                if (Flush() is { } before) yield return before;
                var marker = trimmed[..3];
                var tag = trimmed[3..].Trim().Split(' ', '{')[0];
                int indent = line.Length - line.TrimStart().Length;
                var body = new List<string>();
                for (i++; i < lines.Length && !lines[i].TrimStart().StartsWith(marker, StringComparison.Ordinal); i++)
                    body.Add(lines[i].Length >= indent && lines[i][..indent].Trim().Length == 0 ? lines[i][indent..] : lines[i]);
                var source = string.Join("\n", body);
                yield return () => Fence(source, tag, palette);
                continue;
            }

            if (trimmed.Length == 0)
            {
                if (Flush() is { } before) yield return before;
                continue;
            }

            int level = trimmed.TakeWhile(c => c == '#').Count();
            if (level is > 0 and <= 6 && trimmed.Length > level && trimmed[level] == ' ')
            {
                if (Flush() is { } before) yield return before;
                var heading = trimmed[(level + 1)..].TrimEnd('#', ' ');
                yield return () => Heading(heading, level, palette, folder);
                continue;
            }

            // Underlined headings.
            if (paragraph.Count > 0 && (trimmed.All(c => c == '=') || trimmed.All(c => c == '-')))
            {
                var heading = string.Join(" ", paragraph).Trim();
                paragraph.Clear();
                int underline = trimmed[0] == '=' ? 1 : 2;
                yield return () => Heading(heading, underline, palette, folder);
                continue;
            }

            if (Rule.IsMatch(line))
            {
                if (Flush() is { } before) yield return before;
                yield return () => new Border { Height = 2, Background = palette.Border, Margin = new Thickness(0, 8, 0, 8) };
                continue;
            }

            if (trimmed.StartsWith('>'))
            {
                if (Flush() is { } before) yield return before;
                var quoted = new List<string>();
                for (; i < lines.Length && lines[i].TrimStart().StartsWith('>'); i++)
                    quoted.Add(lines[i].TrimStart()[1..].TrimStart(' '));
                i--;
                var inner = string.Join("\n", quoted);
                yield return () => Quote(inner, folder, palette);
                continue;
            }

            if (line.Contains('|') && i + 1 < lines.Length && TableRule.IsMatch(lines[i + 1]))
            {
                if (Flush() is { } before) yield return before;
                var rows = new List<string[]> { Cells(line) };
                for (i += 2; i < lines.Length && lines[i].Contains('|') && lines[i].Trim().Length > 0; i++) rows.Add(Cells(lines[i]));
                i--;
                yield return () => Table(rows, folder, palette);
                continue;
            }

            if (ImageOnly.Match(trimmed) is { Success: true } picture)
            {
                if (Flush() is { } before) yield return before;
                yield return () => Picture(picture.Groups["src"].Value, picture.Groups["alt"].Value, folder, palette);
                continue;
            }

            var item = ListItem.Match(line);
            if (item.Success)
            {
                if (Flush() is { } before) yield return before;
                var content = new StringBuilder(item.Groups[3].Value);
                // Indented lines that are not new list items continue this one.
                while (i + 1 < lines.Length && lines[i + 1].Length > 0 && char.IsWhiteSpace(lines[i + 1][0]) &&
                       lines[i + 1].Trim().Length > 0 && !ListItem.IsMatch(lines[i + 1]) && !lines[i + 1].TrimStart().StartsWith("```", StringComparison.Ordinal))
                    content.Append(' ').Append(lines[++i].Trim());
                var indent = item.Groups[1].Value.Replace("\t", "    ").Length;
                var marker = item.Groups[2].Value;
                var body = content.ToString();
                yield return () => Bullet(indent, marker, body, folder, palette);
                continue;
            }

            // Indented code block.
            if (paragraph.Count == 0 && line.StartsWith("    ", StringComparison.Ordinal))
            {
                var body = new List<string>();
                for (; i < lines.Length && (lines[i].StartsWith("    ", StringComparison.Ordinal) || lines[i].Trim().Length == 0); i++)
                    body.Add(lines[i].Length >= 4 ? lines[i][4..] : "");
                i--;
                var source = string.Join("\n", body).TrimEnd();
                yield return () => Fence(source, "", palette);
                continue;
            }

            // Layout-only HTML (centering wrappers and the like) is not shown.
            if (Regex.IsMatch(trimmed, @"^</?(p|div|br|picture|source|center|details|summary|h[1-6])\b[^>]*>$", RegexOptions.IgnoreCase)) continue;
            paragraph.Add(line);
        }
        if (Flush() is { } last) yield return last;
    }

    private static string[] Cells(string line)
    {
        var value = line.Trim();
        if (value.StartsWith('|')) value = value[1..];
        if (value.EndsWith('|') && !value.EndsWith("\\|", StringComparison.Ordinal)) value = value[..^1];
        return Regex.Split(value, @"(?<!\\)\|").Select(c => c.Trim().Replace("\\|", "|")).ToArray();
    }

    private static FrameworkElement Heading(string text, int level, PreviewPalette palette, string folder)
    {
        double size = level switch { 1 => 28, 2 => 22, 3 => 18, 4 => 16, _ => 14.5 };
        var block = Prose(text, palette, folder, size);
        block.FontWeight = FontWeights.SemiBold;
        if (level == 6) block.Foreground = palette.Muted;
        var border = new Border { Child = block, Margin = new Thickness(0, 10, 0, 0) };
        if (level <= 2)
        {
            border.BorderBrush = palette.Border;
            border.BorderThickness = new Thickness(0, 0, 0, 1);
            border.Padding = new Thickness(0, 0, 0, 8);
        }
        return border;
    }

    private static FrameworkElement Fence(string source, string language, PreviewPalette palette)
    {
        var lines = SyntaxHighlighter.Highlight(source, language.Length > 0 ? language : "txt");
        var row = CodeBlockRow(lines, 0, Math.Min(lines.Count, MaxLines), palette, numbered: false);
        row.ColumnSpacing = 0;
        return new Border
        {
            Background = palette.Panel, CornerRadius = new CornerRadius(8),
            Child = new ScrollViewer
            {
                Content = row, Padding = new Thickness(16, 12, 16, 12),
                HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
            }
        };
    }

    private static FrameworkElement Quote(string inner, string folder, PreviewPalette palette)
    {
        var stack = new StackPanel { Spacing = 8 };
        foreach (var block in MarkdownBlocks(inner, folder, palette)) stack.Children.Add(block());
        foreach (var child in stack.Children.OfType<TextBlock>()) child.Foreground = palette.Muted;
        return new Border { BorderBrush = palette.Border, BorderThickness = new Thickness(4, 0, 0, 0), Padding = new Thickness(14, 2, 0, 2), Child = stack };
    }

    private static FrameworkElement Bullet(int indent, string marker, string body, string folder, PreviewPalette palette)
    {
        var symbol = char.IsDigit(marker[0]) ? marker.TrimEnd('.', ')') + "." : indent >= 2 ? "◦" : "•";
        if (body.StartsWith("[ ] ", StringComparison.Ordinal)) (symbol, body) = ("☐", body[4..]);
        else if (body.StartsWith("[x] ", StringComparison.OrdinalIgnoreCase)) (symbol, body) = ("✓", body[4..]);

        var grid = new Grid { ColumnSpacing = 8, Margin = new Thickness(6 + Math.Min(indent, 16) * 10, -6, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var mark = Label(symbol, palette.Text, 14.5);
        mark.MinWidth = 16;
        var content = Prose(body, palette, folder, 14.5);
        Grid.SetColumn(content, 1);
        grid.Children.Add(mark);
        grid.Children.Add(content);
        return grid;
    }

    private static FrameworkElement Table(List<string[]> rows, string folder, PreviewPalette palette)
    {
        int columns = Math.Min(12, rows.Max(r => r.Length));
        var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
        for (int c = 0; c < columns; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int r = 0; r < Math.Min(rows.Count, 200); r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int c = 0; c < columns; c++)
            {
                var block = Prose(c < rows[r].Length ? rows[r][c] : "", palette, folder, 13.5);
                block.MaxWidth = 340;
                if (r == 0) block.FontWeight = FontWeights.SemiBold;
                var cell = new Border
                {
                    Child = block, Padding = new Thickness(12, 7, 12, 7), BorderBrush = palette.Border,
                    BorderThickness = new Thickness(c == 0 ? 1 : 0, r == 0 ? 1 : 0, 1, 1),
                    Background = r == 0 ? palette.Panel : palette.Background
                };
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }
        return new ScrollViewer
        {
            Content = grid, HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
    }

    // Images, links, code, bold, italic and strikethrough inside one paragraph.
    private static readonly Regex Inline = new(
        @"(?<code>`+)(?<codeText>.+?)\k<code>" +
        @"|!\[(?<alt>[^\]]*)\]\((?<image>[^)\s]+)[^)]*\)" +
        @"|<img\b[^>]*?\balt=""(?<htmlAlt>[^""]*)""[^>]*>" +
        @"|\[(?<label>(?:!\[[^\]]*\]\([^)]*\)|[^\]])+)\]\((?<url>[^)\s]+)[^)]*\)" +
        @"|<(?<auto>https?://[^>\s]+)>" +
        @"|(?<bare>https?://[^\s<>()]+[^\s<>().,;:!?'""])" +
        @"|\*\*(?<bold>.+?)\*\*|(?<![\w])__(?<bold2>.+?)__(?![\w])" +
        @"|~~(?<strike>.+?)~~" +
        @"|\*(?<italic>[^*\s](?:[^*]*[^*\s])?)\*|(?<![\w])_(?<italic2>[^_\s](?:[^_]*[^_\s])?)_(?![\w])" +
        @"|<br\s*/?>|</?[a-zA-Z][^>]*>",
        RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    private static TextBlock Prose(string text, PreviewPalette palette, string folder, double size)
    {
        var block = new TextBlock
        {
            FontSize = size, Foreground = palette.Text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
            LineHeight = Math.Round(size * 1.55)
        };
        try { AddInlines(block.Inlines, text, palette, folder, 0); }
        catch (Exception e) when (e is RegexMatchTimeoutException or ArgumentException) { block.Text = text; }
        return block;
    }

    private static void AddInlines(InlineCollection target, string text, PreviewPalette palette, string folder, int depth)
    {
        int start = 0;
        void Plain(string value)
        {
            if (value.Length > 0) target.Add(new Run { Text = System.Net.WebUtility.HtmlDecode(Regex.Replace(value, @"\\([\\`*_{}\[\]()#+\-.!|>~])", "$1")) });
        }

        foreach (Match m in Inline.Matches(text))
        {
            Plain(text[start..m.Index]);
            start = m.Index + m.Length;
            var g = m.Groups;
            if (g["code"].Success)
                target.Add(new Run { Text = g["codeText"].Value, FontFamily = Mono, Foreground = palette.For(TokenKind.Constant) });
            else if (g["image"].Success)
                target.Add(new Run { Text = g["alt"].Value.Length > 0 ? $"[{g["alt"].Value}]" : "[image]", Foreground = palette.Muted });
            else if (g["htmlAlt"].Success)
                target.Add(new Run { Text = g["htmlAlt"].Value, Foreground = palette.Muted });
            else if (g["label"].Success || g["auto"].Success || g["bare"].Success)
            {
                var url = g["url"].Success ? g["url"].Value : g["auto"].Success ? g["auto"].Value : g["bare"].Value;
                var label = g["label"].Success ? Regex.Replace(g["label"].Value, @"!\[([^\]]*)\]\([^)]*\)", "$1") : url;
                // Only web and mail links are clickable; a document must not be able to launch local programs.
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto")
                {
                    var link = new Hyperlink { NavigateUri = uri, Foreground = palette.Link };
                    link.Inlines.Add(new Run { Text = label });
                    ToolTipService.SetToolTip(link, url);
                    target.Add(link);
                }
                else target.Add(new Run { Text = label, Foreground = palette.Link });
            }
            else if (g["bold"].Success || g["bold2"].Success)
            {
                var span = new Span { FontWeight = FontWeights.SemiBold };
                Nested(span.Inlines, g["bold"].Success ? g["bold"].Value : g["bold2"].Value);
                target.Add(span);
            }
            else if (g["italic"].Success || g["italic2"].Success)
            {
                var span = new Span { FontStyle = Windows.UI.Text.FontStyle.Italic };
                Nested(span.Inlines, g["italic"].Success ? g["italic"].Value : g["italic2"].Value);
                target.Add(span);
            }
            else if (g["strike"].Success)
            {
                var span = new Span { TextDecorations = Windows.UI.Text.TextDecorations.Strikethrough };
                Nested(span.Inlines, g["strike"].Value);
                target.Add(span);
            }
            else if (m.Value.StartsWith("<br", StringComparison.OrdinalIgnoreCase))
                target.Add(new LineBreak());
            // Other HTML tags are dropped; their text stays.
        }
        Plain(text[start..]);

        void Nested(InlineCollection inner, string value)
        {
            if (depth < 4) AddInlines(inner, value, palette, folder, depth + 1);
            else inner.Add(new Run { Text = value });
        }
    }

    // Pictures next to the document are shown. Web images are not fetched: previewing a file must not go online.
    private static FrameworkElement Picture(string source, string alt, string folder, PreviewPalette palette)
    {
        FrameworkElement Fallback() => Label(alt.Length > 0 ? $"[{alt}]" : "[image]", palette.Muted, 13);
        if (source.Contains("://", StringComparison.Ordinal) || source.StartsWith(@"\\", StringComparison.Ordinal)) return Fallback();
        try
        {
            var path = Path.GetFullPath(Path.Combine(folder, Uri.UnescapeDataString(source.Split('#', '?')[0])));
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(path) || new FileInfo(path).Length > 8 * 1024 * 1024) return Fallback();
            if (Path.GetExtension(path).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp")) return Fallback();
            var bitmap = new BitmapImage(new Uri(path));
            var image = new Image
            {
                Source = bitmap, Stretch = Stretch.Uniform,
                MaxWidth = 720, MaxHeight = 420, HorizontalAlignment = HorizontalAlignment.Left
            };
            // Small pictures (icons, badges) keep their own size instead of being stretched.
            image.ImageOpened += (_, _) => image.MaxWidth = Math.Min(720, bitmap.PixelWidth);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(image, alt);
            return image;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or UriFormatException or NotSupportedException)
        {
            return Fallback();
        }
    }

    // ---- Files that cannot be shown ----

    public static FrameworkElement Unsupported(string fileName, long bytes, PreviewPalette palette, Action showHex)
    {
        var hex = new Button { Content = "Show bytes", HorizontalAlignment = HorizontalAlignment.Center };
        hex.Click += (_, _) => showHex();
        var note = Label("This file is not text, so there is no preview.", palette.Muted, 14);
        note.TextAlignment = TextAlignment.Center;
        var card = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(32) };
        card.Children.Add(new FontIcon { Glyph = "", FontSize = 40, Foreground = palette.Muted });
        card.Children.Add(note);
        card.Children.Add(hex);
        return Framed(fileName, SystemData.Size(bytes), card, palette);
    }
}
