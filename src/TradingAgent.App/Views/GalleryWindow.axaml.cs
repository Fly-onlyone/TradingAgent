using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using TradingAgent.App.Theme;
using TradingAgent.App.ViewModels;

namespace TradingAgent.App.Views;

/// <summary>
/// Every control of the kit on one page, in the chosen preset. Opened with <c>--gallery</c> instead
/// of the app, to compare the look with the previous UI side by side.
/// </summary>
public sealed partial class GalleryWindow : Window
{
    private const string Argument = "--gallery";

    public GalleryWindow()
    {
        InitializeComponent();

        // The gallery has no view model: the tiles are built here, one set per size, from the presets.
        // The tile of the theme in use shows its edge, as in the app.
        var inUse = (Application.Current as ShellApp)?.Preset;
        TilesLarge.ItemsSource = BuildTiles(inUse);
        TilesCompact.ItemsSource = BuildTiles(inUse);
    }

    private static List<ThemeChoiceViewModel> BuildTiles(ThemePreset? inUse) =>
        [.. ThemePreset.All.Select(preset => new ThemeChoiceViewModel(preset) { IsActive = ReferenceEquals(preset, inUse) })];

    /// <summary>True when the command line asks for the gallery instead of the app.</summary>
    public static bool IsRequested(string[] args) => Array.IndexOf(args, Argument) >= 0;

    /// <summary>
    /// Reads <c>--theme &lt;id&gt;</c> and <c>--shot &lt;file&gt;</c>. With a shot file the gallery saves its
    /// picture there and the process ends.
    /// </summary>
    public static (ThemePreset Preset, string? ShotFile) Options(string[] args)
    {
        return (ThemePreset.ById(OptionValue(args, "--theme")), OptionValue(args, "--shot"));
    }

    /// <summary>The word after <paramref name="name"/> on the command line, or null; shared with the page pictures.</summary>
    internal static string? OptionValue(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    /// <summary>Saves a picture of the whole gallery, however long it is, as a PNG file.</summary>
    /// <remarks>
    /// Drawn into a bitmap, not grabbed from the screen: the picture is the same whether or not the
    /// window is visible. What the render thread draws on its own (ripples, moving backgrounds) is
    /// not in it.
    /// </remarks>
    public async Task SaveAsync(string file)
    {
        // Let transitions that start with the first layout come to rest.
        await Task.Delay(TimeSpan.FromMilliseconds(400));
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

        var size = Page.Bounds.Size;
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height)), new Vector(96, 96));
        bitmap.Render(Page);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        bitmap.Save(file, PngBitmapEncoderOptions.Default);
    }
}
