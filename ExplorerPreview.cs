using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Data.Pdf;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.Media.Playback;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Ocr;
using Windows.Storage;
using Windows.Storage.Streams;

namespace CrispHaze;

public sealed partial class MainWindow
{
    private static async Task<SoftwareBitmap> BitmapFor(string path, uint max)
    {
        using var input = await (await StorageFile.GetFileFromPathAsync(path)).OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(input);
        double scale = Math.Min(1, max / (double)Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        var transform = new BitmapTransform
        {
            ScaledWidth = Math.Max(1, (uint)(decoder.PixelWidth * scale)),
            ScaledHeight = Math.Max(1, (uint)(decoder.PixelHeight * scale))
        };
        return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
    }

    private static async Task<string> ReadImageText(string path)
    {
        var ocr = OcrEngine.TryCreateFromUserProfileLanguages() ?? throw new IOException("Install a Windows OCR language first.");
        using var bitmap = await BitmapFor(path, Math.Min(3000, OcrEngine.MaxImageDimension));
        return (await ocr.RecognizeAsync(bitmap)).Text;
    }

    private static async Task ConvertImage(string path)
    {
        using var bitmap = await BitmapFor(path, 8192);
        using var output = new InMemoryRandomAccessStream();
        var options = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(0.8f, Windows.Foundation.PropertyType.Single) };
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output, options);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();
        output.Seek(0);
        using var reader = new DataReader(output);
        await reader.LoadAsync((uint)output.Size);
        var bytes = new byte[output.Size];
        reader.ReadBytes(bytes);
        ExplorerLibrary.NewCopy(path, bytes, " (converted)", ".jpg");
    }

    private ExplorerPane? _spotPane;
    private List<ExplorerEntry> _spotItems = [];
    private int _spotIndex, _spotVersion;
    private MediaPlayer? _player;
    private MediaSource? _mediaSource;
    private MediaPlayerElement? _video;
    private NumberBox? _page;

    private Task PreviewFile(ExplorerEntry entry)
    {
        if (_activePane == null) return Task.CompletedTask;
        if (entry.IsFolder) return BrowseTree(entry.Path, _activePane);
        _spotPane = _activePane;
        _spotItems = _spotPane.VisibleFiles();
        _spotIndex = _spotItems.FindIndex(f => f.Path == entry.Path);
        if (_spotIndex < 0) { _spotItems = [entry]; _spotIndex = 0; }
        Spotlight.Visibility = Visibility.Visible;
        SpotClose.Focus(FocusState.Programmatic);
        return RenderSpotlight();
    }

    private void ClearSpotlight()
    {
        _spotVersion++;
        _page = null;
        _player?.Pause();
        _video?.SetMediaPlayer(null);
        _player?.Dispose();
        _mediaSource?.Dispose();
        _mediaSource = null;
        _video = null;
        _player = null;
        SpotBody.Children.Clear();
    }

    private void CloseSpotlight()
    {
        if (_spotPane == null) return;
        ClearSpotlight();
        Spotlight.Visibility = Visibility.Collapsed;
        if (FilesPage?.Visibility == Visibility.Visible) _spotPane.FocusFiles();
        _spotItems.Clear();
        _spotPane = null;
    }

    private void SpotClose_Click(object sender, RoutedEventArgs e) => CloseSpotlight();

    private void Spotlight_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, Spotlight)) CloseSpotlight();
    }

    private void StepSpot(int delta)
    {
        if (_spotPane == null || _spotIndex + delta < 0 || _spotIndex + delta >= _spotItems.Count) return;
        _spotIndex += delta;
        _spotPane.SelectFile(_spotItems[_spotIndex]);
        _ = RenderSpotlight();
    }

    private void Spotlight_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape || e.Key == VirtualKey.Space)
        {
            if (!e.KeyStatus.WasKeyDown) CloseSpotlight();
        }
        else if (e.OriginalSource is TextBox) return;
        else if (e.Key == VirtualKey.Left) StepSpot(-1);
        else if (e.Key == VirtualKey.Right) StepSpot(1);
        else if (_page != null && e.Key is VirtualKey.PageDown or VirtualKey.PageUp)
            _page.Value = Math.Clamp(_page.Value + (e.Key == VirtualKey.PageDown ? 1 : -1), 1, _page.Maximum);
        else if (e.Key == VirtualKey.K && _player != null)
        {
            if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing) _player.Pause();
            else _player.Play();
        }
        else return;
        e.Handled = true;
    }

    private async Task RenderSpotlight()
    {
        SpotClose.Focus(FocusState.Programmatic);
        ClearSpotlight();
        int version = _spotVersion;
        var entry = _spotItems[_spotIndex];
        // Screen readers hear which file is being previewed (the preview itself has no title bar).
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(SpotClose, entry.Name);
        bool isMedia = entry.SmartCategory is "Images" or "Videos" or "Audio";
        // Always opaque: nothing behind the preview may show through.
        SpotBody.Background = isMedia && entry.SmartCategory != "Images"
            ? new SolidColorBrush(Colors.Black)
            : ThemeBrushes.Get("SolidBackgroundFillColorSecondaryBrush");
        SpotBody.Children.Add(new ProgressRing { IsActive = true });
        try
        {
            var content = await LoadPreview(entry, version);
            if (version != _spotVersion || content == null) return;
            SpotBody.Children.Clear();
            SpotBody.Children.Add(content);
            if (content is ScrollViewer scroll) scroll.Focus(FocusState.Programmatic);
        }
        catch (Exception ex)
        {
            if (version != _spotVersion) return;
            SpotBody.Background = ThemeBrushes.Get("SolidBackgroundFillColorSecondaryBrush");
            SpotBody.Children.Clear();
            SpotBody.Children.Add(new TextBlock { Text = "Preview unavailable\n" + ex.Message, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(24), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        }
    }

    private async Task<FrameworkElement?> LoadPreview(ExplorerEntry entry, int version)
    {
        string path = entry.Path;
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".svg") return await TextPreview(entry, version);
        if (entry.SmartCategory == "Images")
        {
            using var bitmap = await BitmapFor(path, 2400);
            if (version != _spotVersion) return null;
            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(bitmap);
            return new Image { Source = source, Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
        }
        if (entry.SmartCategory is "Videos" or "Audio")
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            if (version != _spotVersion) return null;
            _mediaSource = MediaSource.CreateFromStorageFile(file);
            _player = new MediaPlayer { Source = _mediaSource };
            _video = new MediaPlayerElement { AreTransportControlsEnabled = true };
            _video.SetMediaPlayer(_player);
            _player.Play();
            return _video;
        }
        if (ext == ".pdf")
        {
            var pdf = await PdfDocument.LoadFromFileAsync(await StorageFile.GetFileFromPathAsync(path));
            if (version != _spotVersion) return null;
            var image = new Image();
            var pages = _page = new NumberBox { Minimum = 1, Maximum = pdf.PageCount, Value = 1, Width = 130,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, HorizontalAlignment = HorizontalAlignment.Center };
            async Task Render()
            {
                if (!double.IsFinite(pages.Value) || version != _spotVersion) return;
                uint index = (uint)Math.Clamp(pages.Value, 1, pdf.PageCount) - 1;
                using var page = pdf.GetPage(index);
                using var stream = new InMemoryRandomAccessStream();
                await page.RenderToStreamAsync(stream, new PdfPageRenderOptions { DestinationWidth = 1350, DestinationHeight = (uint)Math.Clamp(1350 * page.Size.Height / page.Size.Width, 1, 3200) });
                stream.Seek(0);
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(stream);
                if (version == _spotVersion && (int)pages.Value == index + 1) image.Source = bitmap;
            }
            await Render();
            pages.ValueChanged += (_, _) => _ = RunTool(Render);
            var panel = new Grid { RowSpacing = 6 };
            panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(pages, 1);
            panel.Children.Add(image);
            panel.Children.Add(pages);
            return panel;
        }
        if (ext == ".obj") return await PreviewModel(path);
        if (ext is ".zip" or ".tar" or ".7z" or ".rar" or ".gz" or ".docx" or ".xlsx" or ".pptx" or ".odt")
        {
            string listing = await Task.Run(() =>
            {
                if (ext == ".zip")
                {
                    using var archive = ZipFile.OpenRead(path);
                    return string.Join("\n", archive.Entries.Take(3000).Select(e => $"{e.FullName}   {e.Length:N0} B"));
                }
                if (ext is ".tar" or ".7z" or ".rar" or ".gz") return ListArchive(path);
                return ExplorerLibrary.ReadDocument(path);
            });
            return PlainView(listing);
        }
        return await TextPreview(entry, version);
    }

    private static FrameworkElement PlainView(string text) => new ScrollViewer
    {
        Padding = new Thickness(24), IsTabStop = true,
        Content = new TextBlock { Text = text, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap }
    };

    // Markdown is rendered; other text files are shown as highlighted source; binary files get a short note.
    private async Task<FrameworkElement?> TextPreview(ExplorerEntry entry, int version)
    {
        string path = entry.Path;
        bool markdown = Path.GetExtension(path).ToLowerInvariant() is ".md" or ".markdown" or ".mdown" or ".mdx";
        var (text, truncated, lines) = await Task.Run(() =>
        {
            if (TextPreviewReader.Read(path) is not { } file) return ((string?)null, false, (List<List<CodeToken>>?)null);
            var body = file.Text;
            // Minified JSON and XML are easier to read laid out.
            if (!file.Truncated && body.Length < 400_000 && body.AsSpan().Count('\n') < 3)
            {
                try { body = ExplorerLibrary.Format(path, body).ReplaceLineEndings("\n"); }
                catch (Exception e) when (e is System.Text.Json.JsonException or System.Xml.XmlException) { }
            }
            return (body, file.Truncated, markdown ? null : SyntaxHighlighter.Highlight(body.TrimEnd('\n'), entry.Name));
        });
        if (version != _spotVersion) return null;

        var palette = PreviewPalette.Current();
        SpotBody.Background = palette.Background;
        bool Wanted() => version == _spotVersion;
        FrameworkElement view;
        if (text == null)
        {
            view = PreviewViews.Unsupported(entry.Name, new FileInfo(path).Length, palette, async () =>
            {
                var bytes = await Task.Run(() => ExplorerLibrary.Hex(path));
                if (!Wanted()) return;
                SpotBody.Children.Clear();
                SpotBody.Children.Add(Sized(PreviewViews.Code(entry.Name + " (first 64 KB)", SyntaxHighlighter.Highlight(bytes.ReplaceLineEndings("\n"), "hex.txt"), false, palette, Wanted)));
            });
        }
        else view = markdown
            ? PreviewViews.Markdown(entry.Name, Path.GetDirectoryName(path)!, text, truncated, palette, Wanted)
            : PreviewViews.Code(entry.Name, lines!, truncated, palette, Wanted);
        return Sized(view);
    }

    // One steady size for every text preview, whatever the file holds.
    private FrameworkElement Sized(FrameworkElement view)
    {
        var window = Navigation.XamlRoot.Size;
        view.Width = Math.Clamp(window.Width - 120, 280, 1100);
        view.Height = Math.Clamp(window.Height - 110, 240, 820);
        return view;
    }

    private static string ListArchive(string path)
    {
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "tar.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Environment.SystemDirectory, ArgumentList = { "-tf", path }
        };
        using var process = System.Diagnostics.Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var names = new List<string>();
        while (process.StandardOutput.ReadLine() is { } name)
            if (names.Count < 3000) names.Add(name);
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException(error.GetAwaiter().GetResult());
        return string.Join("\n", names);
    }

    private async Task EditCopy(ExplorerEntry item, bool hex, ExplorerPane pane)
    {
        if (hex && item.Bytes > 65536) throw new IOException("Hex editing supports files up to 64 KiB.");
        if (!hex && Path.GetExtension(item.Path).ToLowerInvariant() is ".docx" or ".pptx" or ".xlsx" or ".odt")
            throw new IOException("Office documents support preview only.");
        var content = await Task.Run(() => hex ? ExplorerLibrary.Hex(item.Path) : ExplorerLibrary.ReadDocument(item.Path));
        var editor = new TextBox { Text = content, AcceptsReturn = true, Height = 365, Width = 460, TextWrapping = TextWrapping.Wrap, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas") };
        if (await ToolDialog(item.Name, editor, "Save a copy").ShowAsync() != ContentDialogResult.Primary) return;
        var bytes = hex ? Convert.FromHexString(string.Concat(editor.Text.Where(c => !char.IsWhiteSpace(c)))) : Encoding.UTF8.GetBytes(editor.Text.ReplaceLineEndings());
        var output = ExplorerLibrary.NewCopy(item.Path, bytes, " (edited)");
        await pane.RefreshAsync();
        ExplorerGlobalStatus.Text = "Saved " + output;
    }

    private async Task BrowseTree(string folder, ExplorerPane pane)
    {
        var tree = new TreeView { Height = 360, Width = 450, SelectionMode = TreeViewSelectionMode.Single };
        var paths = new Dictionary<TreeViewNode,string>();
        TreeViewNode Node(string path)
        {
            var node = new TreeViewNode { Content = Path.GetFileName(path) is { Length: > 0 } name ? name : path, HasUnrealizedChildren = true };
            paths[node] = path;
            return node;
        }
        var root = Node(folder);
        tree.RootNodes.Add(root);
        tree.Expanding += (sender, e) => _ = RunTool(async () =>
        {
            var node = e.Node;
            if (!node.HasUnrealizedChildren) return;
            var path = paths[node];
            node.HasUnrealizedChildren = false;
            var children = await Task.Run(() => Directory.GetDirectories(path, "*", new EnumerationOptions { AttributesToSkip = System.IO.FileAttributes.ReparsePoint | System.IO.FileAttributes.Hidden }).Order().ToArray());
            foreach (var child in children) node.Children.Add(Node(child));
        });
        root.IsExpanded = true;
        if (await ToolDialog(folder, tree, "Open tab").ShowAsync() == ContentDialogResult.Primary && tree.SelectedNode is { } selected)
            pane.OpenNewTab(paths[selected]);
    }

    private async Task WatchChanges(string folder)
    {
        var log = new ListView { Width = 460, Height = 350 };
        using var watcher = new FileSystemWatcher(folder);
        void Record(object _, FileSystemEventArgs e) => DispatcherQueue.TryEnqueue(() =>
        {
            log.Items.Insert(0, $"{DateTime.Now:T}   {e.ChangeType}   {e.Name}");
            if (log.Items.Count > 200) log.Items.RemoveAt(200);
        });
        watcher.Created += Record; watcher.Deleted += Record; watcher.Renamed += Record; watcher.Changed += Record;
        watcher.EnableRaisingEvents = true;
        await ToolDialog("Changes in " + folder, log).ShowAsync();
    }

    private async Task FolderInsights(string folder, List<ExplorerEntry> rows, ExplorerPane pane)
    {
        var drive = new DriveInfo(Path.GetPathRoot(folder)!);
        var files = rows.Where(r => !r.IsFolder).ToList();
        var panel = new StackPanel { Width = 435, Spacing = 8 };
        var space = new TextBlock();
        void Update() => space.Text = $"{SystemData.Size(drive.AvailableFreeSpace)} free on {drive.Name}  ·  {files.Count:N0} files in this listing";
        Update();
        panel.Children.Add(space);
        var total = Math.Max(1, files.Sum(r => r.Bytes));
        var dialog = ToolDialog("Folder insights", panel);
        void Group(string name, List<ExplorerEntry> group)
        {
            var bytes = group.Sum(r => r.Bytes);
            var button = new Button { Content = $"{name}   ·   {group.Count:N0}   ·   {SystemData.Size(bytes)}", HorizontalAlignment = HorizontalAlignment.Stretch };
            button.Click += (_, _) => { dialog.Hide(); pane.ShowSearchResults(name, group, false); };
            panel.Children.Add(button);
            panel.Children.Add(new ProgressBar { Maximum = total, Value = bytes });
        }
        foreach (var group in files.GroupBy(r => r.SmartCategory).OrderByDescending(g => g.Sum(r => r.Bytes))) Group(group.Key, group.ToList());
        Group("Over 100 MB", files.Where(r => r.Bytes >= 104857600).ToList());
        Group("Modified over a year ago", files.Where(r => r.ModifiedUtc < DateTime.UtcNow.AddYears(-1)).ToList());
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => { try { Update(); } catch { timer.Stop(); } };
        timer.Start();
        try { await dialog.ShowAsync(); } finally { timer.Stop(); }
    }
}
