using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ToolDisc;

internal static class Program
{
    internal const string DummyGameArg = "--dummy-game";

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length >= 2 &&
            string.Equals(args[0], DummyGameArg, StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(args[1], out int parentPid))
        {
            string gameTitle = args.Length >= 3 ? args[2] : "Discord Game";
            RunDummyGameWindowWin32(parentPid, gameTitle);
            return;
        }

        RunMainGui();
    }

    // Isolated in a NoInlining method so --dummy-game never JIT-loads WinForms / System.Drawing.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunMainGui()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new Form1());
    }

    /// <summary>
    /// Compacts managed memory (including LOH) and asks Windows to trim unused working-set pages.
    /// Call only after startup, large one-shot fetches, or run completion — never in tight loops.
    /// </summary>
    internal static void TrimProcessMemory()
    {
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            EmptyWorkingSet(GetCurrentProcess());
        }
        catch
        {
        }
    }

    /// <summary>
    /// Runs a minimal pure-Win32 minimized top-level window (no WinForms / GDI+ assemblies loaded)
    /// so Discord Desktop detects both the process image path and an unowned visible HWND.
    /// Automatically exits if the parent ToolDisc process terminates.
    /// </summary>
    private static void RunDummyGameWindowWin32(int parentPid, string gameTitle)
    {
        IntPtr parentHandle = OpenProcess(SynchronizeAccess, false, (uint)parentPid);
        IntPtr hInstance = GetModuleHandleW(null);
        const string className = "ToolDiscDummyHost";

        // Keep delegate alive for the entire lifetime of the message loop.
        WndProcDelegate wndProc = (hwnd, msg, wParam, lParam) =>
        {
            switch (msg)
            {
                case WmTimer:
                    if (parentHandle != IntPtr.Zero && WaitForSingleObject(parentHandle, 0) != WaitTimeout)
                    {
                        DestroyWindow(hwnd);
                        return IntPtr.Zero;
                    }
                    return IntPtr.Zero;
                case WmDestroy:
                    KillTimer(hwnd, WatchdogTimerId);
                    PostQuitMessage(0);
                    return IntPtr.Zero;
                default:
                    return DefWindowProcW(hwnd, msg, wParam, lParam);
            }
        };

        var wc = new WndClassEx
        {
            cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProc),
            hInstance = hInstance,
            lpszClassName = className
        };

        RegisterClassExW(ref wc);

        IntPtr hwnd = CreateWindowExW(
            0,
            className,
            gameTitle,
            WsOverlappedWindow,
            CwUseDefault,
            CwUseDefault,
            320,
            100,
            IntPtr.Zero,
            IntPtr.Zero,
            hInstance,
            IntPtr.Zero);

        if (hwnd == IntPtr.Zero)
        {
            if (parentHandle != IntPtr.Zero)
                CloseHandle(parentHandle);
            return;
        }

        // Minimized without stealing focus from the user's active window.
        ShowWindow(hwnd, SwShowMinNoActive);
        SetTimer(hwnd, WatchdogTimerId, 2000, IntPtr.Zero);

        // Trim CLR startup pages immediately so the idle dummy process uses minimal RAM.
        TrimProcessMemory();

        while (GetMessageW(out Msg msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        GC.KeepAlive(wndProc);
        if (parentHandle != IntPtr.Zero)
        {
            CloseHandle(parentHandle);
        }
    }

    private const uint SynchronizeAccess = 0x00100000;
    private const uint WaitTimeout = 0x00000102;
    private const uint WsOverlappedWindow = 0x00CF0000;
    private const int CwUseDefault = unchecked((int)0x80000000);
    private const int SwShowMinNoActive = 7;
    private const uint WmDestroy = 0x0002;
    private const uint WmTimer = 0x0113;
    private const nuint WatchdogTimerId = 1;

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, nuint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr hwnd;
        public uint message;
        public nuint wParam;
        public nint lParam;
        public uint time;
        public PointStruct pt;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WndClassEx lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern nuint SetTimer(IntPtr hWnd, nuint nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(IntPtr hWnd, nuint uIDEvent);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Msg lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref Msg lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);
}
