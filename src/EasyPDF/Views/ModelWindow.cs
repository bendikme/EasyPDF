using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shell;
using EasyPDF.Resources;
using EasyPDF.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace EasyPDF.Views;

/// <summary>
/// A model has its own window. WebView2 only sees the bundled viewer and the selected bytes - or, for
/// STEP, IGES, BREP and IFC, the triangles <see cref="ModelReader"/> made of them.
/// </summary>
internal sealed class ModelWindow : Window
{
    private const string Page = "https://preview.easypdf.invalid/index.html";

    /// <summary>What the page can hold of a SolidWorks file: a browser's arrays end at two gigabytes.</summary>
    private const long MostBytes = 2000L << 20;
    private readonly CancellationTokenSource _closing = new();
    private readonly WebView2 _view = new() { AllowExternalDrop = false };
    internal string FilePath { get; }

    internal ModelWindow(string path)
    {
        FilePath = path;
        Title = Path.GetFileName(path) + " — EasyPDF";
        // Room for the model beside its structure, where the screen has it.
        Width = Math.Min(1360, SystemParameters.WorkArea.Width * 0.9);
        Height = Math.Min(860, SystemParameters.WorkArea.Height * 0.9);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (App.QuietWindows)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -5000;
            ShowActivated = ShowInTaskbar = false;
        }
        Content = _view;
        TaskbarItemInfo = new TaskbarItemInfo();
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
            browser.WebMessageReceived += ShowProgress;
            if (Path.GetExtension(FilePath).Equals(".sldasm", StringComparison.OrdinalIgnoreCase))
                browser.WebMessageReceived += SendArchive;
            var start = new
            {
                kind = "start",
                ext = Path.GetExtension(FilePath)[1..].ToLowerInvariant(), lang = UiLanguage.Current,
                saved = Strings.Model_Saved, partial = Strings.Model_Partial, picture = Strings.Model_Picture,
                hint = Strings.Model_Hint, fit = Strings.Model_Home, reading = Strings.Model_Reading, failed = Strings.Model_Failed,
                progress = Strings.Model_Progress, leftOut = Strings.Model_LeftOut, tooLarge = Strings.Model_TooLarge,
                packAndGo = Strings.Model_PackAndGo, packAndGoHint = Strings.Model_PackAndGoHint,
                resolved = Strings.Model_Resolved, archiveFailed = Strings.Model_ArchiveFailed,
                representations = new
                {
                    title = Strings.Model_Representation, surface = Strings.Model_Surfaces, wireframe = Strings.Model_Wireframe,
                    both = Strings.Model_SurfacesAndEdges, hidden = Strings.Model_HiddenLines, triangles = Strings.Model_Triangles,
                },
                projections = new { title = Strings.Model_Projection, perspective = Strings.Model_Perspective, orthographic = Strings.Model_Orthographic },
                shadows = Strings.Model_Shadows,
                parts = new { clear = Strings.Model_PartClear, solid = Strings.Model_PartSolid, hidden = Strings.Model_PartHide, zoom = Strings.Model_PartZoom, all = Strings.Model_PartsShowAll },
                tree = new { title = Strings.Model_Structure, search = Strings.Model_Search, nothing = Strings.Model_NoMatch, hide = Strings.Model_PartHide, show = Strings.Model_PartShow },
                measure = new
                {
                    title = Strings.Model_Measure, remove = Strings.Model_MeasureRemove, clear = Strings.Model_MeasureClear, close = Strings.Model_MeasureClose,
                    modes = new { title = Strings.Model_Measure, distance = Strings.Model_Distance, angle = Strings.Model_Angle, diameter = Strings.Model_Diameter },
                    snaps = new
                    {
                        title = Strings.Model_Snap, auto = Strings.Model_SnapAuto, corner = Strings.Model_SnapCorner, middle = Strings.Model_SnapMiddle,
                        centre = Strings.Model_SnapCentre, edge = Strings.Model_SnapEdge, surface = Strings.Model_SnapSurface, face = Strings.Model_SnapFace,
                    },
                    kinds = new { cylinder = Strings.Model_Cylinder, point = Strings.Model_Point },
                    steps = new
                    {
                        distance = new[] { Strings.Model_ClickFirst, Strings.Model_ClickNext },
                        angle = new[] { Strings.Model_ClickCorner, Strings.Model_ClickSide, Strings.Model_ClickOther },
                        diameter = new[] { Strings.Model_ClickRound },
                    },
                },
            };
            if (ModelReader.Reads(FilePath))
            {
                Tell(start);
                await ReadModel();
            }
            else await Post(FilePath, MostBytes, start);
        }
        catch (Exception ex) { Failed(ex); }
        finally { TaskbarItemInfo.ProgressState = TaskbarItemProgressState.None; }
    }

    /// <summary>Hands the page what the reader says. Closing the window stops the reader, wherever it is.</summary>
    private async Task ReadModel()
    {
        TaskbarItemInfo.ProgressState = TaskbarItemProgressState.Normal;
        using var reader = await Task.Run(() => ModelReader.Start(FilePath));
        for (var batches = 0; ;)
        {
            var message = await reader.NextAsync(_closing.Token);
            if (_closing.IsCancellationRequested) return;
            switch (message.Kind)
            {
                case ModelReader.Kind.Progress:
                    TaskbarItemInfo.ProgressValue = message.Percent / 100.0;
                    Tell(new { kind = "progress", percent = message.Percent });
                    break;
                case ModelReader.Kind.Triangles or ModelReader.Kind.Lines or ModelReader.Kind.Structure:
                    var browser = _view.CoreWebView2;
                    using (var buffer = browser.Environment.CreateSharedBuffer((ulong)message.Data.Length))
                    {
                        using (var output = buffer.OpenStream()) output.Write(message.Data.Span);
                        browser.PostSharedBufferToScript(buffer, CoreWebView2SharedBufferAccess.ReadOnly, message.Kind switch
                        {
                            ModelReader.Kind.Lines => """{"kind":"lines"}""",
                            ModelReader.Kind.Structure => """{"kind":"structure"}""",
                            _ => """{"kind":"triangles"}""",
                        });
                    }
                    batches++;
                    break;
                case ModelReader.Kind.Done:
                    Tell(new { kind = "done", batches, unread = message.Unread, leftOut = message.LeftOut, unit = message.Unit });
                    return;
                case ModelReader.Kind.Failed:
                    Tell(new
                    {
                        kind = "failed",
                        message = message.Reason switch
                        {
                            ModelReader.Failure.NothingToDraw => Strings.Model_Empty,
                            ModelReader.Failure.OutOfMemory => Strings.Model_Memory,
                            _ => Strings.Model_Failed,
                        },
                    });
                    return;
            }
        }
    }

    /// <summary>What the page reads itself, it also says how far it has come with.</summary>
    private void ShowProgress(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (e.Source != Page || e.TryGetWebMessageAsString()?.Split(' ') is not ["progress", var text] || !int.TryParse(text, out var percent)) return;
        TaskbarItemInfo.ProgressState = percent < 100 ? TaskbarItemProgressState.Normal : TaskbarItemProgressState.None;
        TaskbarItemInfo.ProgressValue = percent / 100.0;
    }

    private void Tell(object message) => _view.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));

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
