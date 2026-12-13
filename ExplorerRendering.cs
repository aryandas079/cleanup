using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Path = System.IO.Path;

namespace CleanApp;

public sealed partial class MainWindow
{
    private FrameworkElement StyledText(string title, string text, bool markdown)
    {
        var block = new TextBlock { IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap };
        var accent = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];
        if (markdown)
        {
            bool code = false;
            foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
            {
                if (line.StartsWith("\u0060\u0060\u0060")) { code = !code; continue; }
                int heading = code ? 0 : line.TakeWhile(c => c == '#').Count();
                if (heading is > 0 and <= 6 && line.ElementAtOrDefault(heading) == ' ')
                    block.Inlines.Add(new Run { Text = line[(heading + 1)..], FontSize = 27 - heading * 2, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                else if (code)
                    block.Inlines.Add(new Run { Text = line, FontFamily = new FontFamily("Consolas"), Foreground = accent });
                else
                {
                    var value = line.StartsWith("- ") || line.StartsWith("* ") ? "•  " + line[2..] : line;
                    int index = 0;
                    foreach (string part in value.Split("**"))
                        block.Inlines.Add(new Run { Text = part, FontWeight = index++ % 2 == 0 ? Microsoft.UI.Text.FontWeights.Normal : Microsoft.UI.Text.FontWeights.Bold });
                }
                block.Inlines.Add(new LineBreak());
            }
        }
        else
        {
            block.FontFamily = new FontFamily("Consolas");
            int start = 0;
            foreach (Match m in Regex.Matches(text, @"//[^\r\n]*|""(?:\\.|[^""\\])*""|\b(?:if|else|using|class|static|public|private|return|def|import|function|const|let|var|new|for|while|async|await|true|false|null|int|void|string)\b|\b\d+\b", RegexOptions.NonBacktracking))
            {
                if (m.Index > start) block.Inlines.Add(new Run { Text = text[start..m.Index] });
                block.Inlines.Add(new Run { Text = m.Value, Foreground = accent, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                start = m.Index + m.Length;
            }
            if (start < text.Length) block.Inlines.Add(new Run { Text = text[start..] });
        }
        return new ScrollViewer { Content = block, Padding = new Thickness(24) };
    }

    private async Task<FrameworkElement> PreviewModel(string path)
    {
        var vertices = new List<Vector3>();
        var edges = new HashSet<(int, int)>();
        await Task.Run(() =>
        {
            foreach (var line in ExplorerLibrary.ReadDocument(path).Split('\n'))
            {
                var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 3) continue;
                float Read(int i) => float.Parse(fields[i], CultureInfo.InvariantCulture);
                if (fields[0] == "v" && fields.Length >= 4)
                {
                    var v = new Vector3(Read(1), Read(2), Read(3));
                    if (!float.IsFinite(v.LengthSquared())) throw new InvalidDataException();
                    vertices.Add(v);
                }
                if (fields[0] is "f" or "l")
                {
                    int Index(string field)
                    {
                        int n = int.Parse(field.Split('/')[0], CultureInfo.InvariantCulture);
                        return n < 0 ? vertices.Count + n : n - 1;
                    }
                    var indices = fields.Skip(1).TakeWhile(f => !f.StartsWith('#')).Select(Index).ToArray();
                    for (int i = fields[0] == "f" ? 0 : 1; i < indices.Length; i++)
                    {
                        int a = indices[i], b = indices[(i + indices.Length - 1) % indices.Length];
                        edges.Add((Math.Min(a, b), Math.Max(a, b)));
                    }
                }
                if (edges.Count > 3000) throw new IOException("Wireframe preview supports up to 3,000 edges.");
            }
        });
        if (edges.Count == 0 || edges.Any(pair => pair.Item1 < 0 || pair.Item2 >= vertices.Count)) throw new InvalidDataException("No usable OBJ faces or lines.");
        Vector3 center = (vertices.Aggregate(Vector3.Min) + vertices.Aggregate(Vector3.Max)) / 2;
        float scale = 145 / Math.Max(0.001f, vertices.Max(v => (v - center).Length()));
        var canvas = new Canvas { Height = 310, Width = 420 };
        var slider = new Slider { Minimum = -180, Maximum = 180, Value = 30, Header = "Rotate" };
        var lines = edges.Select(edge =>
        {
            var line = new Line { Stroke = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"], StrokeThickness = 1 };
            canvas.Children.Add(line);
            return (edge, line);
        }).ToArray();
        void Render()
        {
            var matrix = Matrix4x4.CreateRotationY((float)slider.Value * MathF.PI / 180) * Matrix4x4.CreateRotationX(-0.35f);
            var points = vertices.Select(v => Vector3.Transform((v - center) * scale, matrix)).ToArray();
            foreach (var ((a, b), line) in lines)
            {
                line.X1 = 210 + points[a].X; line.Y1 = 155 - points[a].Y;
                line.X2 = 210 + points[b].X; line.Y2 = 155 - points[b].Y;
            }
        }
        slider.ValueChanged += (_, _) => Render();
        Render();
        return new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Children = { canvas, slider } };
    }
}
