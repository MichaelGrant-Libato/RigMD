using System;
using System.ComponentModel;
using System.IO;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using RigMD.Api.Services;

namespace RigMD.Desktop;

public partial class MainWindow : Window
{
    private readonly string _localApiToken;
    private readonly Task<DesktopApiConnection> _apiReadiness;
    private readonly Func<bool> _apiIsRunning;
    private DesktopApiConnection? _apiConnection;
    private bool _startupRecorded;
    private bool _summaryRecorded;
    private readonly Stopwatch _navigationWatch = new();
    private double _webViewDurationMs;
    private bool _isSavingPdf;
    private bool _exitConfirmationOpen;
    private bool _exitAllowed;
    private Storyboard? _startupActivityMotion;

    public MainWindow(string localApiToken, Task<DesktopApiConnection> apiReadiness, Func<bool> apiIsRunning)
    {
        _localApiToken = localApiToken;
        _apiReadiness = apiReadiness;
        _apiIsRunning = apiIsRunning;
        InitializeComponent();
        Browser.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 7, 12, 18);
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        Closed += (_, _) => StopStartupActivityMotion();
    }

    private void StopStartupActivityMotion()
    {
        _startupActivityMotion?.Remove(this);
        NativeActivitySegment.RenderTransform.BeginAnimation(TranslateTransform.XProperty, null);
        _startupActivityMotion = null;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        var phaseWatch = Stopwatch.StartNew();
        try
        {
            if (SystemParameters.ClientAreaAnimation)
            {
                _startupActivityMotion = ((Storyboard)FindResource("StartupActivityMotion")).Clone();
                _startupActivityMotion.Begin(this, true);
            }
            var userDataFolder = Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                "RigMD",
                "WebView2");

            Directory.CreateDirectory(userDataFolder);

            var environment =
                await CoreWebView2Environment.CreateAsync(
                    browserExecutableFolder: null,
                    userDataFolder: userDataFolder);

            // Set the compositor background before creation, not after its first white frame.
            var controllerOptions = environment.CreateCoreWebView2ControllerOptions();
            controllerOptions.DefaultBackgroundColor = Browser.DefaultBackgroundColor;
            await Browser.EnsureCoreWebView2Async(environment, controllerOptions);
            ConfigureZoomControls();
            Browser.CoreWebView2.Settings.IsPasswordAutosaveEnabled = false;
            Browser.CoreWebView2.Settings.IsGeneralAutofillEnabled = false;
            Browser.CoreWebView2.Settings.AreHostObjectsAllowed = false;
            Browser.CoreWebView2.Settings.IsWebMessageEnabled = false;
            Browser.CoreWebView2.NavigationStarting += (_, args) => args.Cancel = _isSavingPdf ||
                !_apiIsRunning() || _apiConnection == null || !DesktopApiTransport.IsDesktopOrigin(args.Uri);
            Browser.CoreWebView2.FrameNavigationStarting += (_, args) => args.Cancel = true;
            Browser.CoreWebView2.NewWindowRequested += (_, args) => args.Handled = true;

#if !DEBUG
            // Lock down F12 DevTools, right-click Inspect, and browser accelerator keys in Release/Installed builds
            Browser.CoreWebView2.Settings.AreDevToolsEnabled = false;
            Browser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            Browser.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
            Browser.CoreWebView2.Settings.IsStatusBarEnabled = false;
#endif

            _webViewDurationMs = phaseWatch.Elapsed.TotalMilliseconds;
            try { _apiConnection = await _apiReadiness; }
            catch { return; } // App owns the API startup error and shuts down safely.

            Browser.CoreWebView2.ServerCertificateErrorDetected += (_, args) =>
                args.Action = _apiIsRunning() && _apiConnection.AllowsBrowserCertificate(args.RequestUri, args.ServerCertificate.ToPemEncoding())
                    ? CoreWebView2ServerCertificateErrorAction.AlwaysAllow
                    : CoreWebView2ServerCertificateErrorAction.Cancel;
            Browser.CoreWebView2.WebMessageReceived += Browser_WebMessageReceived;
            Browser.CoreWebView2.Settings.IsWebMessageEnabled = true;
            await Browser.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                $"if (window.top === window && window.location.origin === {JsonSerializer.Serialize(DesktopApiTransport.Origin)}) {{ " +
                $"Object.defineProperty(window, '__rigmdLocalApiToken', {{ value: {JsonSerializer.Serialize(_localApiToken)}, writable: false, configurable: false }}); " +
                "Object.defineProperty(window, '__rigmdDesktopPdfExport', { value: true, writable: false, configurable: false }); }");
            _navigationWatch.Restart();
            Browser.Source = new Uri(DesktopApiTransport.Origin);

            Browser.Visibility = Visibility.Visible;
            NativeStartupSplash.Visibility = Visibility.Collapsed;
            StopStartupActivityMotion();
        }
        catch (Exception ex)
        {
            StopStartupActivityMotion();
            LoadingText.Text =
                "RigMD could not load the desktop interface.";

            MessageBox.Show(
                $"WebView2 could not initialize.\n\n{ex.Message}",
                "RigMD Interface Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private async void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_exitAllowed) return;
        // Cancel first so re-entrant close requests cannot bypass the dialog.
        e.Cancel = true;
        if (_exitConfirmationOpen) return;
        _exitConfirmationOpen = true;
        try
        {
            if (new ExitConfirmationDialog(_isSavingPdf) { Owner = this }.ShowDialog() != true) return;
            if (_apiConnection == null)
            {
                _exitAllowed = true;
                Close();
                return;
            }
            using var client = _apiConnection.CreateClient(TimeSpan.FromSeconds(5));
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _localApiToken);
            using var response = await client.PostAsync("/api/desktop/prepare-exit", null);
            if (!response.IsSuccessStatusCode)
            {
                MessageBox.Show(this, "Storage cleanup or app removal may still be running. Complete any Windows prompts and wait for RigMD’s result before closing.", "Keep RigMD open", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            _exitAllowed = true;
            Close();
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            MessageBox.Show(this, "RigMD could not confirm that system actions have finished. Check any open uninstaller before trying to close again.", "Exit check unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _exitConfirmationOpen = false; }
    }

    private async void Browser_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_apiConnection == null || !_apiIsRunning() || !DesktopApiTransport.IsDesktopOrigin(Browser.Source?.AbsoluteUri))
            return;
        if (!_startupRecorded && DesktopPerformanceMessage.TryReadDashboardReady(e.Source, e.WebMessageAsJson, out var startupOutcome))
        {
            _startupRecorded = true;
            // Capture every duration before recording; logging must not inflate another phase.
            var totalMs = App.StartupInitialMs + App.StartupWatch.Elapsed.TotalMilliseconds;
            var dashboardMs = _navigationWatch.Elapsed.TotalMilliseconds;
            await RecordPerformanceAsync("startup.desktop", totalMs, startupOutcome);
            await RecordPerformanceAsync("startup.api_start.desktop", App.ApiStartDurationMs, "completed");
            await RecordPerformanceAsync("startup.api_ready.desktop", App.ApiReadyDurationMs, "completed");
            await RecordPerformanceAsync("startup.webview.desktop", _webViewDurationMs, "completed");
            await RecordPerformanceAsync("startup.dashboard.desktop", dashboardMs, startupOutcome);
            return;
        }
        if (!_summaryRecorded && DesktopPerformanceMessage.TryReadHomeSummaryReady(e.Source, e.WebMessageAsJson, out var summaryOutcome))
        {
            _summaryRecorded = true;
            await RecordPerformanceAsync("startup.summary.desktop", App.StartupInitialMs + App.StartupWatch.Elapsed.TotalMilliseconds, summaryOutcome);
            return;
        }
        if (!DesktopReportExportRequest.TryParse(e.Source, e.WebMessageAsJson, out var request))
            return;
        if (_isSavingPdf) { ReplyToPdfRequest(request!, "busy"); return; }

        _isSavingPdf = true;
        Browser.IsEnabled = false;
        ZoomToolbar.IsEnabled = false;
        string? temporaryPath = null;
        Stopwatch? generationTimer = null;
        var generationOutcome = "failed";
        try
        {
            // Only print when the formatted report is mounted; never export the application shell.
            var hasReport = await Browser.CoreWebView2.ExecuteScriptAsync(
                "Boolean(document.querySelector('.rigmd-print-report .rigmd-report-paper'))");
            if (hasReport != "true") throw new InvalidOperationException("No report is ready.");
            var dialog = new SaveFileDialog
            {
                Title = "Save RigMD report as PDF",
                FileName = request!.FileName,
                DefaultExt = ".pdf",
                Filter = "PDF document (*.pdf)|*.pdf",
                AddExtension = true,
                OverwritePrompt = true
            };
            if (dialog.ShowDialog(this) != true) { ReplyToPdfRequest(request, "canceled"); return; }
            if (!string.Equals(Path.GetExtension(dialog.FileName), ".pdf", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The report needs a PDF filename.");

            generationTimer = Stopwatch.StartNew();
            var settings = Browser.CoreWebView2.Environment.CreatePrintSettings();
            settings.ShouldPrintBackgrounds = true;
            settings.ShouldPrintHeaderAndFooter = false;
            using var pdf = await Browser.CoreWebView2.PrintToPdfStreamAsync(settings);
            var directory = Path.GetDirectoryName(dialog.FileName)!;
            temporaryPath = Path.Combine(directory, $".rigmd-report-{Guid.NewGuid():N}.tmp");
            await using (var destination = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await pdf.CopyToAsync(destination);
            // Preserve any existing report until the replacement PDF has been written completely.
            File.Move(temporaryPath, dialog.FileName, overwrite: true);
            temporaryPath = null;
            generationOutcome = "completed";
            ReplyToPdfRequest(request, "saved");
        }
        catch (Exception)
        {
            // Do not send local paths or exception details to the page.
            ReplyToPdfRequest(request!, "error");
        }
        finally
        {
            if (temporaryPath != null)
            {
                try { File.Delete(temporaryPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            generationTimer?.Stop();
            _isSavingPdf = false;
            Browser.IsEnabled = true;
            ZoomToolbar.IsEnabled = true;
            if (generationTimer != null)
                await RecordPerformanceAsync("pdf.desktop", generationTimer.Elapsed.TotalMilliseconds, generationOutcome);
        }
    }

    private async Task RecordPerformanceAsync(string operation, double durationMs, string outcome)
    {
        try
        {
            if (_apiConnection == null) return;
            using var client = _apiConnection.CreateClient(TimeSpan.FromSeconds(3));
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _localApiToken);
            using var response = await client.PostAsJsonAsync("/api/performance", new { id = Guid.NewGuid(), operation, durationMs, outcome, mode = operation.StartsWith("startup.", StringComparison.Ordinal) ? "essential_home" : "normal" });
        }
        catch { /* Performance recording must never block startup or PDF use. */ }
    }

    private void ReplyToPdfRequest(DesktopReportExportRequest request, string status)
    {
        try
        {
            Browser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
            {
                type = "rigmd:report-pdf-result", requestId = request.RequestId, status
            }));
        }
        catch (InvalidOperationException) { /* The browser may have closed during system shutdown. */ }
    }

    private void ConfigureZoomControls()
    {
        Browser.CoreWebView2.Settings.IsZoomControlEnabled = true;
        // Pinch page-scaling bypasses ZoomFactor and can clip controls outside the viewport.
        Browser.CoreWebView2.Settings.IsPinchZoomEnabled = false;
        Browser.ZoomFactorChanged += Browser_ZoomFactorChanged;
        SetZoom(DesktopZoomPolicy.Default);
        ZoomToolbar.Visibility = Visibility.Visible;
    }

    private void SetZoom(double factor)
    {
        var bounded = DesktopZoomPolicy.Clamp(factor);
        if (Math.Abs(Browser.ZoomFactor - bounded) > 0.0001)
            Browser.ZoomFactor = bounded;
        ZoomResetButton.Content = $"{bounded * 100:0}%";
        ZoomOutButton.IsEnabled = bounded > DesktopZoomPolicy.Minimum;
        ZoomInButton.IsEnabled = bounded < DesktopZoomPolicy.Maximum;
    }

    private void ChangeZoom(DesktopZoomCommand command) =>
        SetZoom(DesktopZoomPolicy.Apply(Browser.ZoomFactor, command));

    private void Browser_ZoomFactorChanged(object? sender, EventArgs e) => SetZoom(Browser.ZoomFactor);

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ChangeZoom(DesktopZoomCommand.Decrease);
    private void ZoomReset_Click(object sender, RoutedEventArgs e) => ChangeZoom(DesktopZoomCommand.Reset);
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ChangeZoom(DesktopZoomCommand.Increase);

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Browser.CoreWebView2 == null) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        var command = DesktopZoomPolicy.FromKey(KeyInterop.VirtualKeyFromKey(key),
            modifiers.HasFlag(ModifierKeys.Control), modifiers.HasFlag(ModifierKeys.Alt));
        if (command == DesktopZoomCommand.None) return;
        e.Handled = true;
        // WebView2 forwards accelerator input synchronously; defer browser changes until it returns.
        Dispatcher.BeginInvoke(new Action(() => ChangeZoom(command)));
    }
}
