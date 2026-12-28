using System;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Drawing;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal interface IDesktopTarget
{
    Rectangle? CurrentBounds { get; }
    Task<Rectangle> PrepareAsync(CancellationToken cancellation);
    void Focus();
}

internal class WindowsDesktopTarget : IDesktopTarget, IDisposable
{
    private readonly string appId;
    private readonly int waitSeconds;
    private readonly bool deferTimeout;
    private Stopwatch waitClock;
    private Task<uint> activation;
    private SafeWaitHandle activationProcess;
    private uint activationPid;
    private IntPtr readyWindow;
    private Task<bool> inFlightProbe;

    // Only the UI thread changes the selected window. A return to the same
    // bounds after an observed minimize is still a new generation.
    private IntPtr window;
    private Rectangle? bounds;
    private long windowVersion;
    private long readyVersion = -1;
    private long publishedVersion = -1;
    internal Action<IntPtr, Rectangle?> WindowAvailable;

    internal WindowsDesktopTarget(string appId, int waitSeconds = 300, bool deferTimeout = false)
    { this.appId = appId; this.waitSeconds = waitSeconds; this.deferTimeout = deferTimeout; }

    internal void BeginWaiting(bool restart = false)
    {
        if (restart || waitClock == null)
        {
            waitClock = Stopwatch.StartNew();
            LauncherTrace.Log("wait started restart=" + restart);
        }
    }

    internal bool HasTimedOut { get { return waitClock != null && waitClock.Elapsed.TotalSeconds >= waitSeconds; } }
    internal bool IsForeground { get { return window != IntPtr.Zero && GetForegroundWindow() == window; } }

    // All polling and event paths use the same live process identity. A PID
    // alone is unsafe to keep after its process exits and Windows reuses it.
    private uint ActivationProcessId
    {
        get
        {
            const uint waitTimeout = 258;
            if (activationProcess == null) return 0;
            if (WaitForSingleObject(activationProcess, 0) == waitTimeout) return activationPid;
            activationProcess.Dispose();
            activationProcess = null;
            return 0;
        }
    }

    private void RememberActivation(uint pid)
    {
        if (activationProcess != null) activationProcess.Dispose();
        activationProcess = null;
        if (pid == 0) return;
        IntPtr handle = OpenProcess(0x00100000, false, pid); // SYNCHRONIZE
        if (handle == IntPtr.Zero) return; // Fall back to the app identity.
        activationProcess = new SafeWaitHandle(handle, true);
        activationPid = pid;
    }

    public void Dispose()
    {
        if (activationProcess != null) activationProcess.Dispose();
        activationProcess = null;
    }

    internal bool IsHandoffWindowCurrent
    {
        get { return window == readyWindow && IsTargetWindow(readyWindow, ActivationProcessId, true) && !IsIconic(readyWindow); }
    }

    public Rectangle? CurrentBounds
    {
        get { Observe(FindWindow(ActivationProcessId)); return bounds; }
    }

    private void Observe(IntPtr candidate)
    {
        Rectangle? next = ReadBounds(candidate);
        if (window == candidate && bounds == next) return;
        window = candidate;
        bounds = next;
        windowVersion++;
        LauncherTrace.Log("window changed generation=" + windowVersion + " present=" +
            (window != IntPtr.Zero) + " usable=" + bounds.HasValue);
    }

    internal void RefreshWindow()
    {
        Observe(FindWindow(ActivationProcessId));
        if (window == IntPtr.Zero || WindowAvailable == null || publishedVersion == windowVersion) return;
        long publishing = windowVersion;
        WindowAvailable(window, bounds);
        publishedVersion = publishing;
    }

    // Called synchronously by WinEvent. UI notifications are coalesced separately.
    internal bool ObserveWindowEvent(IntPtr candidate, uint kind)
    {
        if (candidate == IntPtr.Zero) return false;
        if (candidate != window)
        {
            uint processId = ActivationProcessId;
            return IsTargetWindow(candidate, processId, false) && !IsTargetWindow(window, processId, true);
        }

        long before = windowVersion;
        Observe(kind == 0x8003 ? IntPtr.Zero : candidate);
        return before != windowVersion;
    }

    public Task<Rectangle> PrepareAsync(CancellationToken cancellation)
    { return PrepareAsync(cancellation, null); }

    internal async Task<Rectangle> PrepareAsync(CancellationToken cancellation, Rectangle? previousReadyBounds)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!deferTimeout) BeginWaiting();
        var context = SynchronizationContext.Current;
        bool stopped = false, pending = false;
        Exception windowFailure = null;
        WinEventProc observer = delegate(IntPtr hook, uint kind, IntPtr candidate,
            int objectId, int childId, uint thread, uint time) {
            if (stopped || objectId != 0 || childId != 0 || windowFailure != null ||
                (kind != 0x8000 && kind != 0x8002 && kind != 0x8003 && kind != 0x800B)) return;
            if (!ObserveWindowEvent(candidate, kind) || pending) return;
            pending = true;
            context.Post(delegate {
                pending = false;
                if (stopped || cancellation.IsCancellationRequested || windowFailure != null) return;
                try { RefreshWindow(); }
                catch (Exception error) { windowFailure = error; }
            }, null);
        };
        GCHandle observerRoot = default(GCHandle);
        IntPtr subscription = IntPtr.Zero;
        if (context is WindowsFormsSynchronizationContext)
        {
            observerRoot = GCHandle.Alloc(observer);
            subscription = SetWinEventHook(0x8000, 0x800B, IntPtr.Zero, observer, 0, 0, 2);
            if (subscription == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                observerRoot.Free();
                throw new Win32Exception(error);
            }
        }
        try
        {
            RefreshWindow();
            if ((window == IntPtr.Zero || IsIconic(window)) && (activation == null || activation.IsCompleted))
            {
                // A synchronous COM activation may outlive a wait. A retry can
                // join this operation, but cannot launch another while it runs.
                LauncherTrace.Log("activation started");
                activation = Task.Run(() => Activate());
                ObserveFault(activation);
            }

            var clock = Stopwatch.StartNew();
            bool rechecking = previousReadyBounds.HasValue && previousReadyBounds == bounds &&
                readyVersion == windowVersion;
            long version = windowVersion;
            long stableSince = rechecking ? -900 : 0;
            long? composerSince = rechecking ? (long?)stableSince : null;
            Task<bool> probe = null;
            long probeVersion = -1;
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                if (HasTimedOut)
                    throw new TimeoutException("确认账户后等待 " + waitSeconds + " 秒仍未检测到 Codex 会话输入框。可继续等待，或退出启动器直接查看 Codex。");
                if (windowFailure != null)
                    throw new InvalidOperationException("无法衔接 Codex 启动窗口：" + windowFailure.Message, windowFailure);

                if (activation != null && activation.IsCompleted)
                {
                    Task<uint> completed = activation;
                    activation = null;
                    if (completed.Status == TaskStatus.RanToCompletion || window == IntPtr.Zero || IsIconic(window))
                        RememberActivation(await completed);
                    LauncherTrace.Log("activation completed status=" + completed.Status);
                }
                RefreshWindow();
                if (version != windowVersion)
                {
                    version = windowVersion;
                    stableSince = clock.ElapsedMilliseconds;
                    composerSince = null;
                }
                if (bounds.HasValue && (!deferTimeout || waitClock != null) &&
                    clock.ElapsedMilliseconds - stableSince >= 900)
                {
                    if (probe == null)
                    {
                        probe = StartProbe(window);
                        probeVersion = version;
                    }
                    if (probe != null && probe.IsCompleted)
                    {
                        Task<bool> completed = probe;
                        probe = null;
                        inFlightProbe = null;
                        bool available;
                        try { available = await completed; }
                        catch (DesktopSignInRequiredException)
                        {
                            if (probeVersion == windowVersion) throw;
                            LauncherTrace.Log("discarded stale sign-in");
                            continue;
                        }
                        if (probeVersion != windowVersion) continue;
                        if (!available) composerSince = null;
                        else
                        {
                            if (!composerSince.HasValue) composerSince = clock.ElapsedMilliseconds;
                            if (clock.ElapsedMilliseconds - composerSince.Value >= 900)
                            {
                                readyWindow = window;
                                readyVersion = windowVersion;
                                return bounds.Value;
                            }
                        }
                    }
                }
                int delay = window == IntPtr.Zero ? 40 : 350;
                if (waitClock != null)
                    delay = (int)Math.Max(1, Math.Min(delay, waitSeconds * 1000L - waitClock.ElapsedMilliseconds));
                await Task.Delay(delay, cancellation);
            }
        }
        finally
        {
            stopped = true;
            if (subscription != IntPtr.Zero && !UnhookWinEvent(subscription))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (observerRoot.IsAllocated) observerRoot.Free();
        }
    }

    // Only one wait owns the target. A cancelled wait leaves its synchronous
    // worker here until it finishes. Never consume its evidence in a new wait.
    private Task<bool> StartProbe(IntPtr candidate)
    {
        if (inFlightProbe != null)
        {
            if (!inFlightProbe.IsCompleted) return null;
            Task<bool> abandoned = inFlightProbe;
            inFlightProbe = null;
            try { abandoned.GetAwaiter().GetResult(); }
            catch (DesktopSignInRequiredException) { /* Old page state. */ }
        }
        inFlightProbe = Task.Run(() => {
            UIntPtr response;
            LauncherTrace.Log("probe start");
            bool responsive = SendMessageTimeout(candidate, 0, UIntPtr.Zero, IntPtr.Zero, 2, 150, out response) != IntPtr.Zero;
            LauncherTrace.Log("native responsive=" + responsive);
            bool ready = responsive && Probe(candidate);
            LauncherTrace.Log("composer available=" + ready);
            return ready;
        });
        ObserveFault(inFlightProbe);
        return inFlightProbe;
    }

    private static void ObserveFault(Task worker)
    {
        worker.ContinueWith(failed => {
            Exception error = failed.Exception.GetBaseException();
            LauncherTrace.Log("worker failure=" + error.GetType().Name);
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    protected virtual bool Probe(IntPtr candidate) { return ConversationReadiness.IsReady(candidate); }

    private static Rectangle? ReadBounds(IntPtr candidate)
    {
        RECT rectangle;
        if (candidate == IntPtr.Zero || IsIconic(candidate) || !GetWindowRect(candidate, out rectangle)) return null;
        var bounds = Rectangle.FromLTRB(rectangle.Left, rectangle.Top, rectangle.Right, rectangle.Bottom);
        return bounds.Width >= 400 && bounds.Height >= 300 ? (Rectangle?)bounds : null;
    }

    private IntPtr FindWindow(uint activatedProcessId)
    {
        if (IsTargetWindow(window, activatedProcessId, true)) return window;
        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate(IntPtr candidate, IntPtr parameter)
        {
            if (!IsTargetWindow(candidate, activatedProcessId, true)) return true;
            found = candidate;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    private bool IsTargetWindow(IntPtr candidate, uint activatedProcessId, bool requireVisible)
    {
        if (candidate == IntPtr.Zero || GetAncestor(candidate, 2) != candidate ||
            (GetWindowLongPtr(candidate, -20).ToInt64() & 0x80) != 0 ||
            (requireVisible && !IsWindowVisible(candidate)) ||
            GetWindow(candidate, 4) != IntPtr.Zero) return false;
        var className = new StringBuilder(128);
        GetClassName(candidate, className, className.Capacity);
        if (!className.ToString().StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal)) return false;
        uint processId;
        GetWindowThreadProcessId(candidate, out processId);
        if (processId == 0 || (processId != activatedProcessId && !MatchesApplication(processId))) return false;
        int cloaked;
        if (DwmGetWindowAttribute(candidate, 14, out cloaked, 4) == 0 && cloaked != 0) return false;
        return true;
    }

    protected virtual bool MatchesApplication(uint processId)
    {
        IntPtr process = OpenProcess(0x1000, false, processId);
        if (process == IntPtr.Zero) return false;
        try
        {
            uint length = 512;
            var identity = new StringBuilder((int)length);
            return GetApplicationUserModelId(process, ref length, identity) == 0 && identity.ToString() == appId;
        }
        finally { CloseHandle(process); }
    }

    protected virtual uint Activate()
    {
        var manager = (IApplicationActivationManager)new ApplicationActivationManager();
        try
        {
            uint processId;
            int result = manager.ActivateApplication(appId, null, 0, out processId);
            Marshal.ThrowExceptionForHR(result);
            return processId;
        }
        finally { Marshal.ReleaseComObject(manager); }
    }

    public void Focus()
    {
        if (window == IntPtr.Zero || !IsWindow(window)) throw new InvalidOperationException("Codex 窗口已关闭。");
        if (IsIconic(window)) ShowWindowAsync(window, 9);
        if (!SetWindowPos(window, IntPtr.Zero, 0, 0, 0, 0, 0x0013))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        SetForegroundWindow(window);
    }

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);
    private delegate void WinEventProc(IntPtr hook, uint kind, IntPtr window, int objectId, int childId, uint thread, uint time);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWinEventHook(
        uint minimum, uint maximum, IntPtr module, WinEventProc observer, uint processId, uint threadId, uint flags);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnhookWinEvent(IntPtr hook);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { internal int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out RECT rectangle);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam, uint flags, uint timeout, out UIntPtr response);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, uint attribute, out int value, int size);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetApplicationUserModelId(IntPtr process, ref uint length, StringBuilder identity);

    [ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
    private class ApplicationActivationManager { }

    [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [PreserveSig]
        int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [MarshalAs(UnmanagedType.LPWStr)] string arguments, uint options, out uint processId);
        [PreserveSig]
        int ActivateForFile([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            IntPtr itemArray, [MarshalAs(UnmanagedType.LPWStr)] string verb, out uint processId);
        [PreserveSig]
        int ActivateForProtocol([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            IntPtr itemArray, out uint processId);
    }
}
