using System.IO;
using System.Runtime;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SudoMcp.Shared;

namespace SudoMcp.Tray;

public sealed class App : Application
{
    const int Relaunch = 73;
    public static bool Quitting { get; private set; }
    public System.Windows.Media.ImageSource? Icon { get; private set; }

    readonly Args args;
    Monitor? monitor;
    Coord? coord;
    MainVm? vm;
    MainWindow? window;
    TrayHost? tray;
    Reclaim? reclaim;
    (Rect Box, bool Max) spot = (Rect.Empty, false);
    Mutex? single;
    EventWaitHandle? showSignal;
    RegisteredWaitHandle? showRegistration;
    // The original tray can remain alive as the desktop daemon's launcher.
    // Its old registered wait must never consume a newer tray's activation.
    static string ShowEvent => Releases.Running == Releases.Base ? Names.ShowEvent : Names.ShowEvent + "." + Releases.Running;
    readonly FaultGuard faults = new(Timing.FaultWindow, Timing.MaxFaults);
    bool recovering, recovered;

    App(Args args) { this.args = args; ShutdownMode = ShutdownMode.OnExplicitShutdown; }

    [STAThread]
    public static int Main(string[] argv)
    {
        if (argv.FirstOrDefault() == AdminNames.Probe) return Releases.MatchesProbe(argv) ? 0 : 2;
        var a = Args.Parse(argv);
        var root = a.Mode == Mode.Tray && a.BackendDir is null && Releases.Running == Releases.Base;
        if (root && Releases.Current != Releases.Base) return RunReleases(argv);
        Launch.Backend = a.BackendDir;
        if (a.Mode == Mode.Export)
        {
            Glyphs.Export(a.Dir ?? Path.Combine(AppContext.BaseDirectory, Names.AssetDir));
            return 0;
        }
        // --language wins for this run only (the approval window inherits it); otherwise the saved choice, then the OS language.
        L.Current = a.Lang ?? Prefs.Load() ?? L.System;
        System.Windows.Forms.Application.EnableVisualStyles();
        var app = new App(a);
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(Names.Styles, UriKind.Absolute) });
        // Offline checks: no tray, no broker, no UAC, no window shown, no log written. Exit code is the number of failures.
        if (a.Mode is Mode.SelfTest or Mode.Render) TrayLog.Enabled = false;
        Theme.Apply(app.Resources);
        if (a.Mode is Mode.SelfTest or Mode.Render) return Check.Run(a.Dir, a.Mode == Mode.Render);
        // Window/taskbar icon drawn from the same vector source as the tray glyph.
        using (var ico = new MemoryStream(Glyphs.AppIco()))
            app.Icon = BitmapFrame.Create(ico, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) => { if (s is Window w && w.Icon is null) w.Icon = app.Icon; }));
        var result = app.Run();
        return root && result == Relaunch ? RunReleases([]) : result;
    }

    // Keep the process monitored by the desktop daemon alive across UI replacements.
    static int RunReleases(string[] args)
    {
        while (true)
        {
            var start = new System.Diagnostics.ProcessStartInfo(Releases.Entry(Releases.Current, AdminNames.Tray))
                { UseShellExecute = false };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var child = System.Diagnostics.Process.Start(start) ?? throw new IOException(AdminNames.Tray);
            child.WaitForExit();
            if (child.ExitCode != Relaunch) return child.ExitCode;
            args = [];
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Keep the tray (and an owned broker's lifetime) intact on a UI fault, and break layout fault storms before they freeze the UI thread.
        DispatcherUnhandledException += (_, x) => HandleFault(x);
        AppDomain.CurrentDomain.UnhandledException += (_, x) => TrayLog.Write(DiagStage.AppDomainFault, $"terminating={x.IsTerminating}", x.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, x) => TrayLog.Write(DiagStage.TaskFault, null, x.Exception);
        var uiFont = (Resources[K.UiFont] as System.Windows.Media.FontFamily)?.Source;
        var monoFont = (Resources[K.MonoFont] as System.Windows.Media.FontFamily)?.Source;
        TrayLog.Write(DiagStage.Started, $"mode={args.Mode} uiFont={uiFont} monoFont={monoFont}");
        switch (args.Mode)
        {
            case Mode.Approve: case Mode.Resume: StartApprove(); break;
            default: StartTray(); break;
        }
    }

    void StartApprove()
    {
        var w = new ApproveWindow(new ApproveVm(args.Id, args.BackendDir, args.Mode == Mode.Resume));
        w.Closed += (_, _) => Shutdown();
        w.Show();
        w.Activate();
    }

    void StartTray()
    {
        single = new Mutex(true, Names.Mutex, out var first);
        if (!first)
        {
            // A second launch is explicit user intent: surface the running instance, then leave.
            try { using var signal = EventWaitHandle.OpenExisting(ShowEvent); signal.Set(); }
            catch (Exception ex) { TrayLog.Write(DiagStage.SignalFailed, null, ex); }
            Shutdown(); return;
        }
        showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEvent);
        showRegistration = ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) => Dispatcher.BeginInvoke(() => Show(null)), null, -1, false);

        monitor = new Monitor(args.BackendDir, s => Dispatcher.BeginInvoke(DispatcherPriority.Background, () => Publish(s)));
        coord = new Coord(g => Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { if (!Quitting) { vm?.Apply(g); tray?.Render(); } }));
        vm = new MainVm(monitor, coord);
        vm.Remotes.Start();
        // Nothing is built until it is needed: the tray runs lean until a notice or the user opens the window.
        vm.Shrink();
        reclaim = new Reclaim(Timing.Reclaim, Hold, Drop);
        TrayTransfer? prior = null;
        if (Releases.Running != Releases.Base && args.BackendDir is null)
        {
            try { prior = Task.Run(() => new AdminClient().SendAsync(new() { Op = AdminOp.JoinTray })).GetAwaiter().GetResult().Tray; }
            catch (Exception ex) { TrayLog.Write(DiagStage.Recovery, AdminNames.Update, ex); }
        }
        tray = new TrayHost(vm, Show, Quit, Warm, prior);
        L.Changed += () => Dispatcher.BeginInvoke(Relang);
        monitor.Start();
        coord.Start();
        if (args.Show || prior?.Show == true) Show(null);
    }

    /// <summary>
    /// Applies a user-picked language. Display only: the broker, the monitor and every grant are untouched and no UAC prompt appears.
    /// An open window is rebuilt in place (same bounds, tab and selection) because XAML labels are read once at load.
    /// </summary>
    void Relang()
    {
        if (vm is null || Quitting) return;
        Theme.Fonts(Resources);
        vm.Relabel();
        tray?.Relabel();
        if (window is null) return;
        var old = window;
        var open = old.IsVisible && old.WindowState != WindowState.Minimized;
        spot = old.Spot;
        window = Make();
        old.Retire();
        if (open) window.Present(vm.Tab); else reclaim?.Arm();
    }

    MainWindow Make()
    {
        var w = new MainWindow(vm!);
        w.Take(spot);
        w.IsVisibleChanged += (_, _) => Idle(w);
        w.StateChanged += (_, _) => Idle(w);
        return w;
    }

    /// <summary>Hidden or minimized starts the teardown countdown; on screen stops it.</summary>
    void Idle(MainWindow w)
    {
        if (!ReferenceEquals(w, window) || Quitting) return;
        if (w.IsVisible && w.WindowState != WindowState.Minimized) reclaim?.Cancel(); else reclaim?.Arm();
    }

    bool Hold() => window is { } w && (w.IsVisible && w.WindowState != WindowState.Minimized || w.Fix is { IsVisible: true })
        || vm?.Busy == true || tray?.Busy == true;

    /// <summary>Tears the idle window down, keeps only its placement, and lets the view model go lean. One collection, here only.</summary>
    void Drop()
    {
        if (window is not { } w || vm is null || Quitting) return;
        spot = w.Spot;
        window = null;
        w.Retire();
        vm.Shrink();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Optimized, true, true);
    }

    /// <summary>A new notice is about to appear: have the window built and laid out (never shown) so Details opens at once.</summary>
    void Warm()
    {
        if (vm is null || Quitting || window is not null) return;
        vm.Grow();
        window = Make();
        window.Warm();
        reclaim?.Arm();
    }

    void Publish(Status s)
    {
        if (vm is null || Quitting) return;
        vm.Apply(s);
        tray?.Render();
        if (args.BackendDir is null && tray is { ChangingAccess: false, Updating: false } && !vm.Busy &&
            Releases.Current != Releases.Running) ReplaceTray();
        else if (args.BackendDir is null && !Quitting && !vm.Busy) _ = vm.RecoverWorker();
    }

    void ReplaceTray()
    {
        if (tray is null || vm is null || monitor is null) return;
        tray.Updating = true;
        try
        {
            var state = tray.Capture(window?.IsVisible == true);
            var request = new AdminRequest { Op = AdminOp.LeaveTray, Id = Releases.Running, Tray = state };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            var reply = Task.Run(() => new AdminClient().SendAsync(request, timeout.Token)).GetAwaiter().GetResult();
            if (!reply.Ok) throw new IOException(reply.Error);
        }
        catch (Exception ex)
        {
            tray.Updating = false;
            TrayLog.Write(DiagStage.Recovery, AdminNames.Update, ex);
            return;
        }
        Quitting = true;
        reclaim?.Cancel();
        tray.Dispose();
        vm.Remotes.Dispose();
        window?.Close();
        coord?.Dispose();
        monitor.Dispose();
        ReleaseShowSignal();
        single?.ReleaseMutex();
        single?.Dispose();
        Shutdown(Relaunch);
    }

    void ReleaseShowSignal()
    {
        showRegistration?.Unregister(null);
        showSignal?.Dispose();
    }

    void Show(Tab? tab)
    {
        if (vm is null || Quitting) return;
        if (recovered) { recovered = false; faults.Reset(); vm.ClearFault(); }
        reclaim?.Cancel();
        vm.Grow();
        window ??= Make();
        window.Present(tab);
    }

    void HandleFault(DispatcherUnhandledExceptionEventArgs x)
    {
        x.Handled = true;
        var action = faults.Record();
        switch (action)
        {
            case FaultAction.Show:
                TrayLog.Write(DiagStage.UiFault, $"action={action} tab={vm?.Tab} winOpen={window?.IsVisible == true}", x.Exception);
                vm?.Fault(x.Exception);
                break;
            case FaultAction.Recover:
                TrayLog.Write(DiagStage.UiFault, $"action={action} tab={vm?.Tab} winOpen={window?.IsVisible == true}", x.Exception);
                RecoverFromFault();
                break;
        }
    }

    void RecoverFromFault()
    {
        if (recovering || Quitting) return;
        recovering = true;
        try
        {
            try { Theme.Fonts(Resources); } catch { }
            var hadWindow = window is not null;
            if (window is { } w) { spot = w.Spot; window = null; w.Retire(); }
            tray?.CloseNotices();
            recovered = true;
            var uiFont = (Resources[K.UiFont] as System.Windows.Media.FontFamily)?.Source;
            var monoFont = (Resources[K.MonoFont] as System.Windows.Media.FontFamily)?.Source;
            TrayLog.Write(DiagStage.FaultRecover, $"hadWindow={hadWindow} uiFont={uiFont} monoFont={monoFont}");
        }
        finally { recovering = false; }
    }

    async void Quit()
    {
        if (monitor is null || vm is null) return;
        if (!ExitPrompt.Confirm(monitor.Owns, vm.RunningCount)) return;
        Quitting = true;
        if (vm.PassMode && tray is not null) await tray.StopPassing();
        TrayLog.Write(DiagStage.Stopped);
        reclaim?.Cancel();
        tray?.Dispose();
        vm.Remotes.Dispose();
        window?.Close();
        coord?.Dispose();
        monitor.Dispose();
        monitor.StopOwned();
        ReleaseShowSignal();
        single?.ReleaseMutex();
        Shutdown();
    }
}

public enum FaultAction { Show, Recover, Suppress }

public sealed class FaultGuard
{
    readonly TimeSpan window;
    readonly int limit;
    readonly Func<DateTimeOffset> clock;
    readonly Queue<DateTimeOffset> times = new();

    public FaultGuard(TimeSpan window, int limit, Func<DateTimeOffset>? clock = null)
    {
        this.window = window; this.limit = limit; this.clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public FaultAction Record()
    {
        var now = clock();
        while (times.Count > 0 && now - times.Peek() > window) times.Dequeue();
        times.Enqueue(now);
        return times.Count == 1 ? FaultAction.Show : times.Count == limit ? FaultAction.Recover : FaultAction.Suppress;
    }

    public void Reset() => times.Clear();
}
