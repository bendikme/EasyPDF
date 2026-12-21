using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using EasyPDF.Resources;
using EasyPDF.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace EasyPDF.Views;

/// <summary>A model has its own window. WebView2 only sees the bundled viewer and the selected bytes.</summary>
internal sealed class ModelWindow : Window
{
    private const string Page = "https://preview.easypdf.invalid/index.html";
    private readonly CancellationTokenSource _closing = new();
    private readonly WebView2 _view = new() { AllowExternalDrop = false };
    internal string FilePath { get; }

    internal ModelWindow(string path)
    {
        FilePath = path;
        Title = Path.GetFileName(path) + " — EasyPDF";
        Width = 1080;
        Height = 760;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (App.QuietWindows)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -5000;
            ShowActivated = ShowInTaskbar = false;
        }
        Content = _view;
        Loaded += Start;
        Closed += (_, _) =>
        {
            _closing.Cancel();
            _view.Dispose();
        };
    }

    private async void Start(object sender, RoutedEventArgs args)
    {
        Loaded -= Start;
        try
        {
            var folder = Path.Combine(AppLog.DataDirectory, "ModelBrowser");
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: folder);
            if (_closing.IsCancellationRequested) return;
            await _view.EnsureCoreWebView2Async(env);
            if (_closing.IsCancellationRequested) return;
            var browser = _view.CoreWebView2;
            browser.Settings.AreHostObjectsAllowed = false;
            browser.Settings.AreDefaultContextMenusEnabled = false;
            browser.Settings.AreBrowserAcceleratorKeysEnabled = false;
            browser.SetVirtualHostNameToFolderMapping("preview.easypdf.invalid", Path.Combine(AppContext.BaseDirectory, "ModelPreview"), CoreWebView2HostResourceAccessKind.Deny);
            browser.NavigationStarting += (_, e) => e.Cancel = e.Uri != Page;
            browser.NewWindowRequested += (_, e) => e.Handled = true;
            browser.WebMessageReceived += SendModel;
            browser.NavigationCompleted += (_, e) =>
            {
                if (!e.IsSuccess) Failed(new InvalidOperationException(e.WebErrorStatus.ToString()));
            };
            browser.Navigate(Page);
        }
        catch (Exception ex) { Failed(ex); }
    }

    private async void SendModel(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            if (e.Source != Page || e.TryGetWebMessageAsString() != "ready") return;
            var browser = _view.CoreWebView2;
            browser.WebMessageReceived -= SendModel;
            if (Path.GetExtension(FilePath).Equals(".sldasm", StringComparison.OrdinalIgnoreCase))
                browser.WebMessageReceived += SendArchive;
            await Post(FilePath, 512L << 20, new
            {
                ext = Path.GetExtension(FilePath)[1..].ToLowerInvariant(), lang = UiLanguage.Current,
                saved = Strings.Model_Saved, partial = Strings.Model_Partial, picture = Strings.Model_Picture,
                hint = Strings.Model_Hint, fit = Strings.Model_Home, reading = Strings.Model_Reading, failed = Strings.Model_Failed,
                packAndGo = Strings.Model_PackAndGo, packAndGoHint = Strings.Model_PackAndGoHint,
                resolved = Strings.Model_Resolved, archiveFailed = Strings.Model_ArchiveFailed,
            });
        }
        catch (Exception ex) { Failed(ex); }
    }

    // PROJ-570: the user chooses the assembly's Pack and Go archive. Only its bytes go to the page,
    // which reads the part files named in the assembly from it in memory. Nothing is extracted to disk.
    private async void SendArchive(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            if (e.Source != Page || e.TryGetWebMessageAsString() != "packandgo") return;
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "Pack and Go (*.zip)|*.zip",
                InitialDirectory = Path.GetDirectoryName(FilePath),
                CheckFileExists = true,
            };
            if (dialog.ShowDialog(this) != true || _closing.IsCancellationRequested) return;
            await OpenArchive(dialog.FileName);
        }
        catch (Exception ex) { AppLog.Warn("Could not read the Pack and Go archive.", ex); }
    }

    internal Task OpenArchive(string path) => Post(path, 1L << 30, new { kind = "archive" });

    private async Task Post(string path, long limit, object data)
    {
        var browser = _view.CoreWebView2;
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        if (input.Length <= 0 || input.Length > limit) throw new InvalidDataException();
        using var buffer = browser.Environment.CreateSharedBuffer((ulong)input.Length);
        using (var output = buffer.OpenStream())
            await input.CopyToAsync(output, _closing.Token);
        if (_closing.IsCancellationRequested) return;
        browser.PostSharedBufferToScript(buffer, CoreWebView2SharedBufferAccess.ReadOnly, JsonSerializer.Serialize(data));
    }

    private void Failed(Exception ex)
    {
        if (_closing.IsCancellationRequested) return;
        AppLog.Warn("Could not open model preview.", ex);
        Content = new TextBlock { Text = Strings.Model_Failed, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    }
}
