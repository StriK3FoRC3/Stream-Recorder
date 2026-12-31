using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using StreamRecorder.App.Controls;
using StreamRecorder.App.Demo;
using StreamRecorder.App.Dialogs;
using StreamRecorder.App.Pages;
using StreamRecorder.App.Services;
using StreamRecorder.App.ViewModels;
using StreamRecorder.Core;

namespace StreamRecorder.App.Screenshots;

/// <summary>
/// <c>--screenshot &lt;folder&gt;</c>: renders every tab, the gallery, the empty pages and the dialogs with the demo engine to PNG files at 1120 x 740.
/// The tabs are rendered once more at the minimum window size into the <c>min</c> sub folder. The window is placed far outside the screen, so nothing shows up for the user.
/// </summary>
public static class ScreenshotRunner
{
    private const int Width = 1120;
    private const int Height = 740;
    private const int MinWidth = 940;
    private const int MinHeight = 620;

    /// <summary>The demo pictures live in a temporary folder: the real data folder is never touched.</summary>
    private static PictureStore _pictures = PictureStore.CreateTemporary();

    public static async Task RunAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        _pictures = PictureStore.CreateTemporary();
        try { await RunCoreAsync(folder); }
        finally
        {
            try { Directory.Delete(_pictures.Folder, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task RunCoreAsync(string folder)
    {
        SeedPictures();

        await using var engine = new DemoEngine();
        await engine.StartAsync();
        ThemeService.Apply(engine.Settings.AccentColor, engine.Settings.Accent2Color);
        LitPattern.SetAnimated(false);   // screenshots show the still bubble pattern (time 0), the same every run
        await CaptureTabs(engine, folder, Width, Height);
        await CaptureTabs(engine, Path.Combine(folder, "min"), MinWidth, MinHeight);

        // Streams tab with the Offline section opened, scrolled down to it.
        var streamsWindow = OpenOffScreen(engine, Width, Height);
        streamsWindow.Streams.OfflineSection.IsOpen = true;
        await streamsWindow.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        FindDescendant<StreamsPage>(streamsWindow)?.ScrollListToEnd();
        await Capture(streamsWindow, Path.Combine(folder, "streams-offline-open.png"));
        streamsWindow.CloseNow();

        // Streams tab, group cards: both collapsed (header-only cards), a search with hits in both groups, and a search without hits.
        streamsWindow = OpenOffScreen(engine, Width, Height);
        streamsWindow.Streams.ActiveSection.IsOpen = false;
        await Capture(streamsWindow, Path.Combine(folder, "streams-collapsed.png"));
        streamsWindow.Streams.ActiveSection.IsOpen = true;
        streamsWindow.Streams.FilterText = "o";
        await Capture(streamsWindow, Path.Combine(folder, "streams-search.png"));
        streamsWindow.Streams.FilterText = "zzz";
        await Capture(streamsWindow, Path.Combine(folder, "streams-search-none.png"));
        streamsWindow.CloseNow();

        // One stream that is not live: the Active card holds only the "No one is live" note.
        await using var soloEngine = new DemoEngine(empty: true);
        soloEngine.AddChannel("Solo", "https://www.twitch.tv/solo", true, RecorderChoice.Auto);
        streamsWindow = OpenOffScreen(soloEngine, Width, Height);
        streamsWindow.Streams.OfflineSection.IsOpen = true;
        await Capture(streamsWindow, Path.Combine(folder, "streams-active-empty.png"));
        streamsWindow.CloseNow();

        // Settings tab with the Accent colors card opened (it is closed in the normal shots), scrolled to it.
        var settingsWindow = OpenOffScreen(engine, Width, Height);
        settingsWindow.ViewModel.Select("Settings");
        await settingsWindow.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        FindDescendant<SettingsPage>(settingsWindow)?.ShowAccentExpanded();
        await Capture(settingsWindow, Path.Combine(folder, "settings-accent.png"));
        settingsWindow.CloseNow();

        // Settings tab scrolled to the Silence card (it sits below the fold in the normal shots).
        settingsWindow = OpenOffScreen(engine, Width, Height);
        settingsWindow.ViewModel.Select("Settings");
        await settingsWindow.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        FindDescendant<SettingsPage>(settingsWindow)?.ShowSilenceCard();
        await Capture(settingsWindow, Path.Combine(folder, "settings-silence.png"));
        settingsWindow.CloseNow();

        // The gallery is not a tab; it only gets its own shots.
        var window = OpenOffScreen(engine, Width, Height);
        var gallery = new GalleryPage(window.Dialogs);
        window.ShowExtraPage(gallery);
        for (var i = 0; i < gallery.ShotCount; i++)
        {
            gallery.ShowShot(i);
            await Capture(window, Path.Combine(folder, i == 0 ? "gallery.png" : $"gallery-{i + 1}.png"));
        }
        window.CloseNow();

        // Edit dialog of a stream that has a picture.
        window = OpenOffScreen(engine, Width, Height);
        window.Streams.EditCommand.Execute(window.Streams.Items.OfType<StreamRowViewModel>().First(r => r.Name == "Moonwave"));
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        await Capture(window, Path.Combine(folder, "edit-dialog-picture.png"));
        window.CloseNow();

        // Add dialog with a valid link typed in, so the detected type line shows.
        window = OpenOffScreen(engine, Width, Height);
        window.Streams.AddCommand.Execute(null);
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        var edit = FindDescendant<StreamEditDialog>(window) ?? throw new InvalidOperationException("The Add dialog did not open.");
        var editVm = (StreamEditViewModel)edit.DataContext;
        editVm.Name = "Nova";
        editVm.Url = "rtspt://stream.vrcdn.live/live/nova";
        await Capture(window, Path.Combine(folder, "add-dialog.png"));
        window.CloseNow();

        // Import result: three new lines, two links already in the list, one line without a link.
        window = OpenOffScreen(engine, Width, Height);
        _ = window.Streams.ImportDroppedAsync(
            "Nova\trtspt://stream.vrcdn.live/live/nova\n" +
            "Wave Rider\thttps://stream.vrcdn.live/live/waverider.live.ts\n" +
            "https://www.twitch.tv/ninja\n" +
            "Moonwave\thttps://stream.vrcdn.live/live/moonwave.live.ts\n" +
            "Pixel`\t\trtsp://stream.vrcdn.live/live/pixel\n" +
            "my favourite DJ, no link yet\n");
        await Capture(window, Path.Combine(folder, "import-result.png"));
        window.CloseNow();

        await using var emptyEngine = new DemoEngine(empty: true);
        var emptyWindow = OpenOffScreen(emptyEngine, Width, Height);
        await Capture(emptyWindow, Path.Combine(folder, "streams-empty.png"));
        foreach (var key in new[] { "Recordings", "Repeats", "Activity" })
        {
            emptyWindow.ViewModel.Select(key);
            await Capture(emptyWindow, Path.Combine(folder, key.ToLowerInvariant() + "-empty.png"));
        }
        emptyWindow.CloseNow();
    }

    /// <summary>One shot per tab; a page with several shots (<see cref="IShotPage"/>) gets <c>name.png</c>, <c>name-2.png</c>, ...</summary>
    private static async Task CaptureTabs(DemoEngine engine, string folder, int width, int height)
    {
        Directory.CreateDirectory(folder);
        var window = OpenOffScreen(engine, width, height);
        foreach (var tab in window.ViewModel.Tabs.ToList())
        {
            window.ViewModel.SelectedTab = tab;
            var name = tab.Key.ToLowerInvariant();
            var shots = tab.Page is IShotPage multi ? multi.ShotCount : 1;
            for (var i = 0; i < shots; i++)
            {
                if (tab.Page is IShotPage page) page.ShowShot(i);
                await Capture(window, Path.Combine(folder, i == 0 ? name + ".png" : $"{name}-{i + 1}.png"));
            }
        }
        window.CloseNow();
    }

    /// <summary>Sample pictures for three of the demo streamers (drawn here, no files are read).</summary>
    private static void SeedPictures()
    {
        foreach (var (name, a, b) in new[]
        {
            ("Moonwave", Colors.OrangeRed, Colors.Gold),
            ("Pixel`", Colors.MediumSeaGreen, Colors.DodgerBlue),
            ("Lofi Girl", Colors.MediumOrchid, Colors.HotPink),
        })
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(new LinearGradientBrush(a, b, 45), null, new Rect(0, 0, 256, 256));
                dc.DrawEllipse(Brushes.White, null, new Point(128, 104), 44, 44);
                dc.DrawEllipse(Brushes.White, null, new Point(128, 250), 84, 84);
            }
            var bitmap = new RenderTargetBitmap(256, 256, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            _pictures.Set(name, ms.ToArray());
        }
    }

    private static T? FindDescendant<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found) return found;
            if (FindDescendant<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    private static MainWindow OpenOffScreen(DemoEngine engine, int width, int height)
    {
        var window = new MainWindow(engine, _pictures)
        {
            Width = width,
            Height = height,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000,
            ShowInTaskbar = false,
            ShowActivated = false,
        };
        window.Show();
        return window;
    }

    private static async Task Capture(Window window, string path)
    {
        await Task.Delay(450); // let fades and slides finish
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

        var root = (FrameworkElement)window.Content;
        var width = (int)root.ActualWidth;
        var height = (int)root.ActualHeight;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            dc.DrawRectangle(
                new VisualBrush(root) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, width, height), Stretch = Stretch.None },
                null, new Rect(0, 0, width, height));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        await using var file = File.Create(path);
        encoder.Save(file);
    }
}
