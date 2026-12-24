using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ImageCatalog.Core;
using ImageCatalog.Wpf.Features.Analysis;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Features.DirectoryNavigation.Autocomplete;
using ImageCatalog.Wpf.Features.DirectoryNavigation.Network;
using ImageCatalog.Wpf.Features.DirectoryNavigation.Network.Discovery;
using ImageCatalog.Wpf.Features.DirectoryNavigation.Network.Interop;

namespace ImageCatalog.Wpf.WindowsTests;

/// <summary>Exercises WPF input routing and optionally probes real Windows network providers.</summary>
internal static partial class Program
{
    /// <summary>Runs the checks inside a real WPF STA dispatcher.</summary>
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--network-worker", StringComparer.Ordinal))
            return RunNetworkWorker(args.Contains("--shell-diagnostics", StringComparer.Ordinal));

        bool background = args.Contains("--background", StringComparer.Ordinal);
        bool useDefaultPopup = args.Contains("--metadata-default-popup", StringComparer.Ordinal);
        if (background && useDefaultPopup)
        {
            Console.Error.WriteLine("--metadata-default-popup requiert le survol natif et ne peut pas être combiné avec --background.");
            return 2;
        }
        string[] groups = ["failure", "thinking", "r7", "r8", "navigation", "metadata-only",
            "people", "thumbnails", "overlay", "worker", "network"];
        var requested = groups.Where(name => name != "network" && args.Contains("--" + name)).ToArray();
        if (requested.Length == 0) requested = groups[..^1];
        if (args.Contains("--network")) requested = [.. requested, "network"];
        string? group = args.FirstOrDefault(arg => arg.StartsWith("--child=", StringComparison.Ordinal))?[8..];
        if (group == null) return RunGroups(requested, args);
        Console.WriteLine($"RUN {group}");
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        application.Resources.MergedDictionaries.Add(new()
        {
            Source = new Uri("/ImageCatalog.Wpf;component/Resources/Styles.xaml", UriKind.Relative)
        });
        application.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                if (background) Console.WriteLine("Mode arrière-plan : événements WPF et ouverture programmée de l’infobulle, sans entrée système.");
                bool metadataDiagnostics = args.Contains("--metadata-diagnostics", StringComparer.Ordinal);
                var checks = new Dictionary<string, Func<Task>>
                {
                    ["failure"] = () => CheckFailureViewAsync(background),
                    ["thinking"] = () => CheckThinkingViewAsync(background),
                    ["r7"] = () => CheckPhotoEditorAsync(),
                    ["r8"] = async () => { await CheckSearchAsync(background); await CheckSearchContinuityAsync(background); },
                    ["navigation"] = () => CheckControlsAsync(background),
                    ["metadata-only"] = () => CheckMetadataControlsAsync(background, metadataDiagnostics, useDefaultPopup),
                    ["people"] = () => CheckPeopleWorkspaceAsync(background),
                    ["thumbnails"] = () => CheckThumbnailProvidersAsync(),
                    ["overlay"] = () => { CheckFaceOverlayRendering(); return Task.CompletedTask; },
                    ["worker"] = () => CheckWorkerLifetimeAsync(),
                    ["network"] = () => RunNetworkProbeAsync(args.Contains("--shell-diagnostics", StringComparer.Ordinal)),
                };
                await checks[group]();
                if (application.Windows.Count != 0)
                    throw new InvalidOperationException($"Nettoyage incomplet · {application.Windows.Count} fenêtre(s) restante(s).");
                application.Shutdown(0);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                application.Shutdown(1);
            }
        });
        return application.Run();
    }

    /// <summary>Gives each group a fresh dispatcher, process lifetime and independent exit status.</summary>
    private static int RunGroups(string[] names, string[] args)
    {
        int failed = 0, unavailable = 0;
        foreach (var name in names)
        {
            try
            {
                var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Exécutable introuvable.");
                var start = new ProcessStartInfo(executable) { UseShellExecute = false };
                if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    start.ArgumentList.Add(typeof(Program).Assembly.Location);
                foreach (string argument in args) start.ArgumentList.Add(argument);
                start.ArgumentList.Add("--child=" + name);
                using var process = Process.Start(start) ?? throw new IOException("Démarrage impossible.");
                if (!process.WaitForExit(180000))
                {
                    failed++;
                    Console.Error.WriteLine($"FAIL {name} · délai dépassé");
                    try { process.Kill(entireProcessTree: true); process.WaitForExit(); }
                    catch (Exception ex) { Console.Error.WriteLine($"Nettoyage {name} · {ex}"); }
                    continue;
                }
                if (process.ExitCode != 0) failed++;
                Console.WriteLine($"{(process.ExitCode == 0 ? "PASS" : "FAIL")} {name} · code {process.ExitCode}");
            }
            catch (Exception ex)
            {
                unavailable++;
                Console.Error.WriteLine($"Non exécuté {name} · {ex}");
            }
        }
        Console.WriteLine($"{names.Length - unavailable} exécutés · {names.Length - failed - unavailable} réussis · {failed} échecs · {unavailable} indisponibles");
        return failed + unavailable == 0 ? 0 : 1;
    }

    /// <summary>Checks native activation, immutable error selection and read-only details after progress.</summary>
    private static async Task CheckFailureViewAsync(bool background)
    {
        var bar = new ImageCatalog.Wpf.Features.StatusBar.StatusBarView();
        var host = new Window { Width = 820, Height = 300, Content = bar, ShowActivated = !background };
        try
        {
            host.Show();
            var history = ImageCatalog.Wpf.Infrastructure.FailureHistory.Shared;
            var expected = await Task.Run(() => history.Report(new IOException("Erreur de test"), "Lecture", "photo.jpg"));
            var button = (Button)bar.FindName("FailureButton");
            await WaitAsync(() => button.IsVisible && button.ActualWidth > 0 && ReferenceEquals(button.DataContext, expected));
            if (background) button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            else NativeInput.Click(host, button);
            await WaitAsync(() => host.OwnedWindows.Count == 1);
            var dialog = host.OwnedWindows[0];
            var detail = Controls<TextBox>(dialog).Single(box => box.IsReadOnly && box.Text == expected.Details);
            history.Report(new InvalidDataException("Autre erreur"), "Écriture");
            if (detail.Text != expected.Details || !detail.Text.Contains("photo.jpg"))
                throw new InvalidOperationException("Diagnostic remplacé pendant la consultation.");
            dialog.Close();
            var chat = (Button)bar.FindName("ConversationButton");
            for (int i = 0; i < 2; i++)
            {
                if (background) chat.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                else NativeInput.Click(host, chat);
                await WaitAsync(() => host.OwnedWindows.Count == 1);
                var viewer = host.OwnedWindows[0];
                if (viewer is not ImageCatalog.Wpf.Features.StatusBar.ConversationWindow)
                    throw new InvalidOperationException("Conversation inaccessible.");
                chat.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (host.OwnedWindows.Count != 1) throw new InvalidOperationException("Conversation dupliquée.");
                viewer.Close();
                if (!background) host.Activate();
            }
        }
        finally { host.Close(); }
    }

    /// <summary>Checks path bindings, focus, routed keys, popup state, and the realized tree selection.</summary>
    private static async Task CheckControlsAsync(bool background)
    {
        var location = Directory.CreateTempSubdirectory("imagecatalog-navigation-");
        try
        {
            var photos = Directory.CreateDirectory(Path.Combine(location.FullName, "Photos été"));
            await File.WriteAllTextAsync(Path.Combine(photos.FullName, "photo.jpg"), "navigation fixture");
            for (int i = 0; i < 160; i++) Directory.CreateDirectory(Path.Combine(photos.FullName, $"Folder {i:D3}"));
            var last = Directory.CreateDirectory(Path.Combine(photos.FullName, "ZZZ outside viewport"));
            var browser = new DirectoryBrowser();
            var network = new NetworkLocations(new TestShares());
            using var session = new DirectorySession(browser);
            var suggestions = new DirectoryAutocompleteViewModel(new DirectorySuggestionProvider(browser, network), TimeSpan.Zero);
            using var address = new DirectoryPathViewModel(session, new TestPicker(), suggestions, network);
            using var directoryTree = new DirectoryTreeViewModel(browser, session, network: network);
            var runner = new TestRunner();
            using var analysis = new AnalysisViewModel(session, () => new(), () => "", runner);
            var pathView = new DirectoryPathView { DataContext = address };
            var treeView = new DirectoryTreeView { DataContext = directoryTree };
            var fallback = new Button { IsDefault = true, Content = "Analyser", Command = analysis.Analyze };
            DockPanel.SetDock(pathView, Dock.Top);
            DockPanel.SetDock(fallback, Dock.Bottom);
            var panel = new DockPanel();
            panel.Children.Add(pathView);
            panel.Children.Add(fallback);
            panel.Children.Add(treeView);
            var window = new Window
            {
                Width = 520, Height = 360, Content = panel, Title = "ImageCatalog navigation tests",
                ShowActivated = !background
            };
            try
            {
                window.Show();
                if (!background) window.Activate();
                var input = (TextBox)pathView.FindName("PathBox");
                var popup = (Popup)pathView.FindName("SuggestionsPopup");
                if (!background) Focus(input);
                await directoryTree.InitializeAsync();

                input.SetCurrentValue(TextBox.TextProperty, Path.Combine(location.FullName, "Pho"));
                await WaitAsync(() => popup.IsOpen);
                Check(address.Text.EndsWith("Pho", StringComparison.Ordinal) && session.Current is null,
                    "Text binding opens suggestion popup without navigating");
                Check(RaiseKey(input, Key.Down).Handled && suggestions.Selected?.Path == photos.FullName,
                    "Arrow selects the suggestion through the preview route");
                Check(RaiseKey(input, Key.Tab).Handled && !popup.IsOpen && session.Current is null &&
                    input.Text == photos.FullName + Path.DirectorySeparatorChar, "Tab inserts a path and keeps focus");
                if (!background) Check(input.IsKeyboardFocused, "Completion preserves focus on the path field");
                Check(RaiseKey(input, Key.Enter).Handled, "Enter is consumed before default button routing");
                await WaitAsync(() => session.Current?.Path == photos.FullName);
                var actualTree = FindVisual<TreeView>(treeView)!;
                await WaitAsync(() => actualTree.SelectedItem is DirectoryNode node && node.FullPath == photos.FullName);
                Check(session.Current?.Files.Count == 1 && runner.Calls == 0,
                    "Enter loads the folder, synchronizes the WPF TreeView, and leaves analysis idle");

                input.SetCurrentValue(TextBox.TextProperty, Path.Combine(location.FullName, "Pho"));
                await WaitAsync(() => popup.IsOpen);
                RaiseKey(input, Key.Down);
                Check(RaiseKey(input, Key.Enter).Handled, "Enter validates the selected suggestion");
                await WaitAsync(() => !popup.IsOpen && session.Current?.Path == photos.FullName && !session.IsLoading);
                Check(runner.Calls == 0, "Enter on a suggestion does not activate the enabled default Analyse button");

                input.SetCurrentValue(TextBox.TextProperty, Path.Combine(location.FullName, "Ph"));
                await WaitAsync(() => popup.IsOpen);
                Check(RaiseKey(input, Key.Escape).Handled && !popup.IsOpen, "Escape dismisses completion");
                input.SetCurrentValue(TextBox.TextProperty, Path.Combine(location.FullName, "P"));
                await WaitAsync(() => popup.IsOpen);
                if (background)
                {
                    input.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, input, fallback)
                        { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
                }
                else Focus(fallback);
                await WaitAsync(() => !popup.IsOpen);
                Check(runner.Calls == 0 && session.Current?.Path == photos.FullName,
                    "Moving focus to another control dismisses the popup without navigating or analyzing");

                if (!background) await CheckNativeCompletionAsync(window, input, popup, photos.FullName, suggestions, session, runner);

                var selectedFolder = directoryTree.SelectedNode!;
                selectedFolder.IsExpanded = true;
                await selectedFolder.LoadAsync();
                actualTree.UpdateLayout();
                var lastNode = selectedFolder.Children.Single(child => child.FullPath == last.FullName);
                await WaitAsync(() => FindContainer(actualTree, selectedFolder) is { IsExpanded: true } parent &&
                    parent.Items.Contains(lastNode) && parent.ItemContainerGenerator.ContainerFromIndex(0) is TreeViewItem);
                Check(FindContainer(actualTree, lastNode) is null, "Far folder is not realized before navigation");
                input.SetCurrentValue(TextBox.TextProperty, last.FullName);
                PressEnter(window, input, background);
                await WaitAsync(() => ReferenceEquals(actualTree.SelectedItem, lastNode) &&
                    FindContainer(actualTree, lastNode) is not null);
                Check(runner.Calls == 0, "Navigation to a far node leaves analysis idle");
                if (!background) Check(input.IsKeyboardFocused, "Navigation preserves keyboard focus");

                input.SetCurrentValue(TextBox.TextProperty, @"\\NAS");
                PressEnter(window, input, background);
                await WaitAsync(() => actualTree.SelectedItem is DirectoryNode { Name: "NAS", Kind: DirectoryNodeKind.Server } server &&
                    server.Children.Any(child => child.Name == "Photos"));
                Check(session.Current?.Path == last.FullName && runner.Calls == 0,
                    "Enter on a server opens its shares without replacing the current physical folder");
            }
            finally { window.Close(); }
        }
        finally { location.Delete(recursive: true); }
    }

    /// <summary>Checks completion through native keyboard and mouse input on the foreground window.</summary>
    private static async Task CheckNativeCompletionAsync(Window window, TextBox input, Popup popup, string photosPath,
        DirectoryAutocompleteViewModel suggestions, DirectorySession session, TestRunner runner)
    {
        Focus(input);
        string prefix = Path.Combine(Path.GetDirectoryName(photosPath)!, "Pho");
        input.SetCurrentValue(TextBox.TextProperty, prefix);
        await WaitAsync(() => popup.IsOpen);
        NativeInput.Press(window, input, Key.Down);
        await WaitAsync(() => suggestions.Selected is not null);
        NativeInput.Press(window, input, Key.Tab);
        await WaitAsync(() => input.Text == photosPath + Path.DirectorySeparatorChar);
        NativeInput.Press(window, input, Key.Enter);
        await WaitAsync(() => !session.IsLoading && input.Text == photosPath);
        Check(input.IsKeyboardFocused && runner.Calls == 0, "Full native Tab and Enter never activate the Analyse default button");

        input.SetCurrentValue(TextBox.TextProperty, prefix);
        await ClickAutocompleteSuggestionAsync(window, popup, input);
        await WaitAsync(() => !popup.IsOpen && input.Text == photosPath + Path.DirectorySeparatorChar);
        Check(input.IsKeyboardFocused && runner.Calls == 0, "A native click completes without navigating or triggering analysis");
    }

    /// <summary>Validates the address through the input route available in the selected test mode.</summary>
    private static void PressEnter(Window window, TextBox input, bool background)
    {
        if (background) Check(RaiseKey(input, Key.Enter).Handled, "Enter is consumed by the path field");
        else NativeInput.Press(window, input, Key.Enter);
    }

    /// <summary>Checks that disposing a provider enumerator awaits native-thread cleanup.</summary>
    private static async Task CheckWorkerLifetimeAsync()
    {
        var worker = new CleanupProbe();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var _ in worker.DiscoverAsync(guard.Token)) break;
        Check(worker.Released && worker.OnSta, "Early disposal releases the worker on its own STA thread");
    }

    /// <summary>Runs real native probes in an isolated process with an external deadline.</summary>
    private static async Task RunNetworkProbeAsync(bool diagnostics)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Test executable unavailable");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--network-worker");
        if (diagnostics) start.ArgumentList.Add("--shell-diagnostics");

        using var probe = Process.Start(start) ?? throw new InvalidOperationException("Native probe could not start");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try { await probe.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (!probe.HasExited)
            {
                try { probe.Kill(entireProcessTree: false); }
                catch (InvalidOperationException) when (probe.HasExited) { }
                await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            throw new TimeoutException("Sonde réseau isolée arrêtée par le banc de tests. Libération coopérative non confirmée.");
        }
        Check(probe.ExitCode == 0, $"Native network probe exited with code {probe.ExitCode}");
    }

    /// <summary>Runs the isolated native worker and preserves failures in its process exit code.</summary>
    private static int RunNetworkWorker(bool diagnostics)
    {
        try
        {
            CheckWindowsNetworkAsync(diagnostics).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    /// <summary>Exercises both native discovery sources and optionally enumerates shares on a named test machine.</summary>
    private static async Task CheckWindowsNetworkAsync(bool diagnostics)
    {
        var locations = new NetworkLocations(new WindowsNetworkShares());
        var providers = new INetworkDiscoveryProvider[] { new ShellNetworkDiscovery(diagnostics ? Console.WriteLine : null), new WNetDiscovery() };
        foreach (var provider in providers)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var observation = timeout.Token.Register(() =>
                Console.WriteLine($"{provider.GetType().Name} : observation terminée. Attente du retour du worker."));
            try
            {
                await foreach (var found in provider.DiscoverAsync(timeout.Token))
                {
                    locations.Remember(found.Name, found.Origin);
                    Console.WriteLine($"{provider.GetType().Name} : {found.Name}");
                }
                Console.WriteLine($"{provider.GetType().Name} a terminé et libéré ses ressources.");
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                Console.WriteLine($"{provider.GetType().Name} : observation interrompue, worker terminé.");
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException or IOException)
            {
                Console.WriteLine($"{provider.GetType().Name} indisponible sur ce réseau : {ex.Message}");
            }
        }
        if (Environment.GetEnvironmentVariable("IMAGECATALOG_TEST_UNC_SERVER") is { Length: > 0 } server)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var observation = timeout.Token.Register(() =>
                Console.WriteLine("NetShareEnum : observation terminée. Attente du retour de l’appel."));
            try
            {
                var shares = await locations.SharesAsync(server, refresh: true, timeout.Token);
                Check(shares.All(name => !string.IsNullOrWhiteSpace(name)), "NetShareEnum returns valid disk-share names");
                Console.WriteLine($"NetShareEnum : {shares.Length} partage(s) disque. Appel terminé.");
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                Console.WriteLine("NetShareEnum : observation interrompue, appel terminé.");
            }
        }
    }

    /// <summary>Assigns actual WPF keyboard focus to a test control.</summary>
    private static void Focus(Control control)
    {
        control.Focus();
        Keyboard.Focus(control);
        Check(control.IsKeyboardFocused, "The test window must have keyboard focus on an interactive desktop");
    }

    /// <summary>Injects a routed key into the focused textbox through its WPF preview event.</summary>
    private static KeyEventArgs RaiseKey(TextBox input, Key key)
    {
        var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(input)!, Environment.TickCount, key)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        input.RaiseEvent(e);
        return e;
    }

    /// <summary>Waits for an asynchronous binding or native callback without blocking the dispatcher.</summary>
    private static async Task WaitAsync(Func<bool> ready, Func<string>? describe = null,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(ready))] string? condition = null)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            while (!ready()) await Task.Delay(20, deadline.Token);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException(describe?.Invoke() ?? condition, ex);
        }
    }

    /// <summary>Waits for the actual popup row, then performs a native click on the same dispatcher turn.</summary>
    private static async Task ClickAutocompleteSuggestionAsync(Window window, Popup popup, TextBox input)
    {
        ListBox? list = null;
        ListBoxItem? row = null;
        int opened = 0, closed = 0;
        EventHandler onOpened = (_, _) => opened++;
        EventHandler onClosed = (_, _) => closed++;
        popup.Opened += onOpened;
        popup.Closed += onClosed;
        /// <summary>Reports the popup layout, native presentation source and input focus.</summary>
        string Snapshot() =>
            $"popupOpen={popup.IsOpen}; opened={opened}; closed={closed}; listPresent={list is not null}; " +
            $"generator={list?.ItemContainerGenerator.Status}; rowPresent={row is not null}; " +
            $"loaded={row?.IsLoaded}; visible={row?.IsVisible}; width={row?.ActualWidth}; height={row?.ActualHeight}; " +
            $"measureValid={row?.IsMeasureValid}; arrangeValid={row?.IsArrangeValid}; " +
            $"presentationSource={row is not null && PresentationSource.FromVisual(row) is not null}; " +
            $"windowActive={window.IsActive}; inputFocused={input.IsKeyboardFocused}; " +
            $"rowFocused={row?.IsKeyboardFocusWithin}; focusedElement={Keyboard.FocusedElement?.GetType().Name}";
        try
        {
            await WaitAsync(() =>
            {
                list = popup.Child is { } content ? FindVisual<ListBox>(content) : null;
                row = list?.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem;
                if (!popup.IsOpen || row is null || !IsNativeVisualReady(row) || !window.IsActive || !input.IsKeyboardFocused)
                    return false;

                try { NativeInput.Click(window, row); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    throw new InvalidOperationException("Native autocomplete click failed. " + Snapshot(), ex);
                }
                return true;
            }, () => "Autocomplete row never became ready for native input. " + Snapshot());
        }
        finally
        {
            popup.Opened -= onOpened;
            popup.Closed -= onClosed;
        }
    }

    /// <summary>Checks realized WPF layout and an attached native window without forcing a layout pass.</summary>
    private static bool IsNativeVisualReady(FrameworkElement element) =>
        element.IsLoaded && element.IsVisible && element.ActualWidth > 0 && element.ActualHeight > 0 &&
        element.IsMeasureValid && element.IsArrangeValid &&
        PresentationSource.FromVisual(element) is HwndSource source && source.Handle != IntPtr.Zero;

    /// <summary>Finds the rendered control of the requested type.</summary>
    private static T? FindVisual<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T control) return control;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (FindVisual<T>(VisualTreeHelper.GetChild(root, i)) is { } child) return child;
        }
        return null;
    }

    /// <summary>Finds the visible container for a specific tree node, if virtualized layout has realized it.</summary>
    private static TreeViewItem? FindContainer(DependencyObject root, DirectoryNode node)
    {
        if (root is TreeViewItem item && ReferenceEquals(item.DataContext, node)) return item;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (FindContainer(VisualTreeHelper.GetChild(root, i), node) is { } child) return child;
        }
        return null;
    }

    /// <summary>Terminates the executable with a failed invariant.</summary>
    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }

    /// <summary>Provides no picker selection during input tests.</summary>
    private sealed class TestPicker : IFolderPicker
    {
        /// <inheritdoc />
        public string? Pick(string? initialPath) => null;
    }

    /// <summary>Provides no network shares during local UI tests.</summary>
    private sealed class TestShares : INetworkShareProvider
    {
        /// <inheritdoc />
        public Task<IReadOnlyList<string>> ListAsync(string server, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<string>>(["Photos", "Archives"]);
    }

    /// <summary>Records any accidental analysis command invocation.</summary>
    private sealed class TestRunner : IAnalysisRunner
    {
        public int Calls { get; private set; }

        /// <inheritdoc />
        public Task RunAsync(AnalysisRequest request, IProgress<AnalysisProgress> progress, Action<string> stateOpened,
            Action<string> diagnostic, CancellationToken token)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    /// <summary>Verifies the same cancellation and cleanup choreography used by native workers.</summary>
    private sealed class CleanupProbe : NativeDiscoveryProvider
    {
        protected override bool RequiresSta => true;
        public bool OnSta { get; private set; }
        public bool Released { get; private set; }

        /// <inheritdoc />
        protected override void Enumerate(Action<NetworkComputer> publish, CancellationToken token)
        {
            try
            {
                OnSta = Thread.CurrentThread.GetApartmentState() == ApartmentState.STA;
                publish(new("Test", ServerOrigin.Shell));
                token.WaitHandle.WaitOne();
            }
            finally { Released = true; }
        }
    }
}
