using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using GHelper.Linux.Helpers;
using GHelper.Linux.I18n;

namespace GHelper.Linux.UI.Views;

// Renders the binary's embedded CHANGELOG.md inside an Avalonia window
// without making any network requests.
public partial class ChangelogWindow : Window
{
    private const string EmbeddedResourceName = "GHelper.Linux.CHANGELOG.md";

    private readonly List<Bitmap> _bitmapSink = new();

    public ChangelogWindow()
    {
        InitializeComponent();
        buttonOpenBrowser.IsVisible = false;

        Labels.LanguageChanged += ApplyLabels;
        ApplyLabels();

        Loaded += (_, _) => _ = LoadAsync();
        Closed += (_, _) => DisposeBitmaps();
    }

    private void ApplyLabels()
    {
        Title = Labels.Get("changelog_title");
        labelTitle.Text = Labels.Get("changelog_title");
        labelLoading.Text = Labels.Get("changelog_loading");
    }

    private async Task LoadAsync()
    {
        string? markdown = await Task.Run(LoadEmbedded);
        if (markdown == null)
        {
            await Dispatcher.UIThread.InvokeAsync(() => ShowError(Labels.Get("changelog_load_failed")));
            return;
        }
        Logger.WriteLine($"ChangelogWindow: rendering changelog from embedded ({markdown.Length} chars)");
        var blocks = ChangelogParser.Parse(markdown);
        await Dispatcher.UIThread.InvokeAsync(() => Render(blocks));
    }

    private static string? LoadEmbedded()
    {
        try
        {
            var asm = typeof(ChangelogWindow).Assembly;
            using var stream = asm.GetManifestResourceStream(EmbeddedResourceName);
            if (stream == null)
            {
                Logger.WriteLine($"ChangelogWindow: embedded resource '{EmbeddedResourceName}' not found");
                return null;
            }
            using var reader = new System.IO.StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex)
        {
            Logger.WriteLine($"ChangelogWindow: embedded load failed: {ex.Message}");
            return null;
        }
    }

    private void Render(List<ChangelogBlock> blocks)
    {
        panelBody.Children.Clear();
        ChangelogRenderer.Render(blocks, panelBody, _bitmapSink);
    }

    private void ShowError(string message)
    {
        panelBody.Children.Clear();
        panelBody.Children.Add(new TextBlock
        {
            Text = message,
            Foreground = MatugenTheme.GetAccentBrush(),
            FontSize = 13,
            Margin = new Avalonia.Thickness(0, 12, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });
    }

    private void DisposeBitmaps()
    {
        lock (_bitmapSink)
        {
            foreach (var bmp in _bitmapSink)
            {
                try
                { bmp.Dispose(); }
                catch { }
            }
            _bitmapSink.Clear();
        }
    }
    private void ButtonOpenBrowser_Click(object? sender, RoutedEventArgs e)
    {
        // Browser link disabled in local fork (button hidden).
    }
}
