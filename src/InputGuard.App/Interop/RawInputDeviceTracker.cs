using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using InputGuard.Core.Input;

namespace InputGuard.App.Interop;

public sealed record ConnectedInputDevicesSummary(
    int InternalKeyboardCount,
    int ExternalKeyboardCount,
    int TouchpadCount,
    int ExternalMouseCount);

/// <summary>
/// High-priority background Win32 Raw Input listener (HWND_MESSAGE + RIDEV_INPUTSINK)
/// that classifies per-event hardware origin:
/// - Internal Laptop Keyboard ("Phím On") vs External USB/Bluetooth Keyboard ("Phím Rời")
/// - Internal Precision/PS2 Touchpad vs External Mouse
/// </summary>
public sealed class RawInputDeviceTracker : IDisposable
{
    private const uint RIM_TYPEMOUSE = 0;
    private const uint RIM_TYPEKEYBOARD = 1;
    private const uint RIM_TYPEHID = 2;

    private const uint RID_INPUT = 0x10000003;
    private const uint RIDI_DEVICENAME = 0x20000007;
    private const uint RIDEV_INPUTSINK = 0x00000100;

    private const int WM_INPUT = 0x00FF;
    private const int WM_QUIT = 0x0012;
    private static readonly nint HWND_MESSAGE = -3;

    private const ushort RI_KEY_BREAK = 0x0001;

    private const int RingSize = 32;

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICELIST
    {
        public nint hDevice;
        public uint dwType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public nint hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType;
        public uint dwSize;
        public nint hDevice;
        public nint wParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public NativeMethods.POINT pt;
    }

    private delegate nint WndProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputDeviceList([In, Out] RAWINPUTDEVICELIST[]? list, ref uint numDevices, uint cbSize);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetRawInputDeviceInfoW(nint hDevice, uint uiCommand, StringBuilder? pData, ref uint pcbSize);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(nint hRawInput, uint uiCommand, byte[]? pData, ref uint pcbSize, uint cbSizeHeader);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint hWnd, uint uMsg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, nint wParam, nint lParam);

    private readonly struct RawKeyRecord(int vk, int scanCode, bool isBreak, KeyboardSourceKind source, long tickMs)
    {
        public readonly int Vk = vk;
        public readonly int ScanCode = scanCode;
        public readonly bool IsBreak = isBreak;
        public readonly KeyboardSourceKind Source = source;
        public readonly long TickMs = tickMs;
    }

    private readonly ConcurrentDictionary<nint, KeyboardSourceKind> _keyboardDeviceCache = new();
    private readonly ConcurrentDictionary<nint, PointerSourceKind> _mouseDeviceCache = new();
    private readonly RawKeyRecord[] _keyRing = new RawKeyRecord[RingSize];
    private readonly ManualResetEventSlim _keyArrivedSignal = new(false);

    private volatile int _ringWriteSeq;
    private long _lastTouchpadTickMs;
    private long _lastExternalMouseTickMs;

    private Thread? _workerThread;
    private volatile uint _workerThreadId;
    private WndProcDelegate? _rootedWndProc;
    private volatile bool _disposed;

    public void EnsureStarted()
    {
        if (_workerThread is not null || _disposed)
        {
            return;
        }

        _workerThread = new Thread(RunRawInputMessageLoop)
        {
            Name = "InputGuardRawInputSink",
            IsBackground = true,
            Priority = ThreadPriority.Highest
        };
        _workerThread.Start();
    }

    public ConnectedInputDevicesSummary GetConnectedHardwareSummary()
    {
        uint count = 0;
        uint cb = (uint)Marshal.SizeOf<RAWINPUTDEVICELIST>();
        if (GetRawInputDeviceList(null, ref count, cb) != 0 || count == 0)
        {
            return new ConnectedInputDevicesSummary(0, 0, 0, 0);
        }

        var list = new RAWINPUTDEVICELIST[count];
        uint fetched = GetRawInputDeviceList(list, ref count, cb);
        if (fetched == uint.MaxValue)
        {
            return new ConnectedInputDevicesSummary(0, 0, 0, 0);
        }

        var internalKbRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var externalKbRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var touchpadRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var externalMouseRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < fetched; i++)
        {
            string path = GetDevicePath(list[i].hDevice);
            if (string.IsNullOrWhiteSpace(path) || IsVirtualOrRootDevice(path))
            {
                continue;
            }

            string hwId = ExtractHardwarePrefix(path);
            if (list[i].dwType == RIM_TYPEKEYBOARD)
            {
                if (ClassifyKeyboardPath(path) == KeyboardSourceKind.External)
                {
                    externalKbRoots.Add(hwId);
                }
                else
                {
                    internalKbRoots.Add(hwId);
                }
            }
            else if (list[i].dwType == RIM_TYPEMOUSE)
            {
                if (ClassifyMousePath(path) == PointerSourceKind.Touchpad)
                {
                    touchpadRoots.Add(hwId);
                }
                else
                {
                    externalMouseRoots.Add(hwId);
                }
            }
        }

        return new ConnectedInputDevicesSummary(
            internalKbRoots.Count,
            externalKbRoots.Count,
            touchpadRoots.Count,
            externalMouseRoots.Count);
    }

    public KeyboardSourceKind ResolveKeyboardSource(int vk, int scanCode, bool isKeyUp, long nowMs)
    {
        if (FindRecentKeySource(vk, scanCode, isKeyUp, nowMs, out KeyboardSourceKind found))
        {
            return found;
        }

        // Wait briefly (up to 2ms) if the Raw Input thread is mid-dispatch for this exact hardware packet
        long deadlineTicks = System.Diagnostics.Stopwatch.GetTimestamp() + (System.Diagnostics.Stopwatch.Frequency / 500);
        while (System.Diagnostics.Stopwatch.GetTimestamp() < deadlineTicks)
        {
            _keyArrivedSignal.Wait(1);
            if (FindRecentKeySource(vk, scanCode, isKeyUp, Environment.TickCount64, out found))
            {
                return found;
            }
        }

        return KeyboardSourceKind.Unknown;
    }

    public PointerSourceKind ResolvePointerSource(long nowMs)
    {
        long tpTick = Interlocked.Read(ref _lastTouchpadTickMs);
        long extTick = Interlocked.Read(ref _lastExternalMouseTickMs);

        if (tpTick > 0 && (nowMs - tpTick) <= 55 && tpTick >= extTick)
        {
            return PointerSourceKind.Touchpad;
        }

        if (extTick > 0 && (nowMs - extTick) <= 55)
        {
            return PointerSourceKind.ExternalMouse;
        }

        return PointerSourceKind.Unknown;
    }

    private bool FindRecentKeySource(int vk, int scanCode, bool isKeyUp, long nowMs, out KeyboardSourceKind source)
    {
        int seq = _ringWriteSeq;
        for (int offset = 0; offset < 12; offset++)
        {
            int idx = (seq - offset) & (RingSize - 1);
            RawKeyRecord rec = _keyRing[idx];
            if (rec.TickMs == 0 || (nowMs - rec.TickMs) > 35)
            {
                continue;
            }

            bool keyMatched = (scanCode != 0 && rec.ScanCode == scanCode) || rec.Vk == vk;
            if (keyMatched && rec.IsBreak == isKeyUp && rec.Source != KeyboardSourceKind.Unknown)
            {
                source = rec.Source;
                return true;
            }
        }

        source = KeyboardSourceKind.Unknown;
        return false;
    }

    private void RunRawInputMessageLoop()
    {
        _workerThreadId = NativeMethods.GetCurrentThreadId();
        nint hInstance = NativeMethods.GetModuleHandleW(null);
        string className = $"InputGuardRawSink_{Environment.ProcessId}";

        _rootedWndProc = RawWndProc;
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = _rootedWndProc,
            hInstance = hInstance,
            lpszClassName = className
        };

        RegisterClassExW(ref wc);
        nint hwnd = CreateWindowExW(0, className, "IGRawSink", 0, 0, 0, 0, 0, HWND_MESSAGE, 0, hInstance, 0);
        if (hwnd == 0)
        {
            return;
        }

        try
        {
            var devices = new RAWINPUTDEVICE[]
            {
                new() { usUsagePage = 0x01, usUsage = 0x06, dwFlags = RIDEV_INPUTSINK, hwndTarget = hwnd }, // Keyboard
                new() { usUsagePage = 0x01, usUsage = 0x02, dwFlags = RIDEV_INPUTSINK, hwndTarget = hwnd }, // Mouse
                new() { usUsagePage = 0x0D, usUsage = 0x05, dwFlags = RIDEV_INPUTSINK, hwndTarget = hwnd }  // Precision Touchpad
            };

            RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());

            while (!_disposed)
            {
                int ret = GetMessageW(out MSG msg, 0, 0, 0);
                if (ret <= 0 || msg.message == WM_QUIT)
                {
                    break;
                }

                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        finally
        {
            DestroyWindow(hwnd);
        }
    }

    private nint RawWndProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == WM_INPUT && lParam != 0)
        {
            ProcessRawInputPacket(lParam);
            return 0;
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private readonly byte[] _packetBuffer = new byte[256];

    private void ProcessRawInputPacket(nint hRawInput)
    {
        uint hdrSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        uint size = (uint)_packetBuffer.Length;
        uint copied = GetRawInputData(hRawInput, RID_INPUT, _packetBuffer, ref size, hdrSize);

        byte[] activeBuf = _packetBuffer;
        if (copied == uint.MaxValue)
        {
            size = 0;
            GetRawInputData(hRawInput, RID_INPUT, null, ref size, hdrSize);
            if (size == 0 || size > 4096)
            {
                return;
            }

            activeBuf = new byte[size];
            if (GetRawInputData(hRawInput, RID_INPUT, activeBuf, ref size, hdrSize) == uint.MaxValue)
            {
                return;
            }
        }

        GCHandle pinned = GCHandle.Alloc(activeBuf, GCHandleType.Pinned);
        RAWINPUTHEADER header;
        try
        {
            header = Marshal.PtrToStructure<RAWINPUTHEADER>(pinned.AddrOfPinnedObject());
        }
        finally
        {
            pinned.Free();
        }

        if (header.hDevice == 0)
        {
            return;
        }

        long nowMs = Environment.TickCount64;

        if (header.dwType == RIM_TYPEHID)
        {
            // Registered exclusively for Precision Touchpad (UsagePage 0x0D, Usage 0x05)
            Interlocked.Exchange(ref _lastTouchpadTickMs, nowMs);
            return;
        }

        if (header.dwType == RIM_TYPEMOUSE)
        {
            PointerSourceKind pKind = _mouseDeviceCache.GetOrAdd(header.hDevice, ClassifyMouseHandle);
            if (pKind == PointerSourceKind.Touchpad)
            {
                Interlocked.Exchange(ref _lastTouchpadTickMs, nowMs);
            }
            else if (pKind == PointerSourceKind.ExternalMouse)
            {
                Interlocked.Exchange(ref _lastExternalMouseTickMs, nowMs);
            }
            return;
        }

        if (header.dwType == RIM_TYPEKEYBOARD && size >= hdrSize + 8)
        {
            int offset = (int)hdrSize;
            ushort makeCode = BitConverter.ToUInt16(activeBuf, offset + 0);
            ushort flags = BitConverter.ToUInt16(activeBuf, offset + 2);
            ushort vKey = BitConverter.ToUInt16(activeBuf, offset + 6);
            bool isBreak = (flags & RI_KEY_BREAK) != 0;

            KeyboardSourceKind kbKind = _keyboardDeviceCache.GetOrAdd(header.hDevice, ClassifyKeyboardHandle);
            if (kbKind != KeyboardSourceKind.Unknown)
            {
                int nextSeq = Interlocked.Increment(ref _ringWriteSeq);
                _keyRing[nextSeq & (RingSize - 1)] = new RawKeyRecord(vKey, makeCode, isBreak, kbKind, nowMs);
                _keyArrivedSignal.Set();
                _keyArrivedSignal.Reset();
            }
        }
    }

    private KeyboardSourceKind ClassifyKeyboardHandle(nint hDevice)
    {
        string path = GetDevicePath(hDevice);
        return string.IsNullOrWhiteSpace(path) || IsVirtualOrRootDevice(path)
            ? KeyboardSourceKind.Unknown
            : ClassifyKeyboardPath(path);
    }

    private PointerSourceKind ClassifyMouseHandle(nint hDevice)
    {
        string path = GetDevicePath(hDevice);
        return string.IsNullOrWhiteSpace(path) || IsVirtualOrRootDevice(path)
            ? PointerSourceKind.Unknown
            : ClassifyMousePath(path);
    }

    private static KeyboardSourceKind ClassifyKeyboardPath(string path)
    {
        // External USB & Bluetooth HID keyboards carry VID_xxxx / VID&xxxx / BTH identifiers
        bool hasUsbOrBtVendor = path.Contains("VID_", StringComparison.OrdinalIgnoreCase)
            || path.Contains("VID&", StringComparison.OrdinalIgnoreCase)
            || path.Contains("BTH", StringComparison.OrdinalIgnoreCase);

        // Exclude known internal Intel/GPIO/ACPI converter bridges
        bool isKnownInternalBridge = path.Contains("ACPI#", StringComparison.OrdinalIgnoreCase)
            || path.Contains("INTC", StringComparison.OrdinalIgnoreCase)
            || path.Contains("CONVERTEDDEVICE", StringComparison.OrdinalIgnoreCase)
            || path.Contains("PNP03", StringComparison.OrdinalIgnoreCase);

        return hasUsbOrBtVendor && !isKnownInternalBridge
            ? KeyboardSourceKind.External
            : KeyboardSourceKind.Internal;
    }

    private static PointerSourceKind ClassifyMousePath(string path)
    {
        bool hasUsbOrBtVendor = path.Contains("VID_", StringComparison.OrdinalIgnoreCase)
            || path.Contains("VID&", StringComparison.OrdinalIgnoreCase)
            || path.Contains("BTH", StringComparison.OrdinalIgnoreCase);

        bool isKnownInternalTouchpad = path.Contains("ACPI#", StringComparison.OrdinalIgnoreCase)
            || path.Contains("DELL", StringComparison.OrdinalIgnoreCase)
            || path.Contains("ELAN", StringComparison.OrdinalIgnoreCase)
            || path.Contains("SYN", StringComparison.OrdinalIgnoreCase)
            || path.Contains("ALPS", StringComparison.OrdinalIgnoreCase)
            || path.Contains("PNP0F", StringComparison.OrdinalIgnoreCase);

        return hasUsbOrBtVendor && !isKnownInternalTouchpad
            ? PointerSourceKind.ExternalMouse
            : PointerSourceKind.Touchpad;
    }

    private static bool IsVirtualOrRootDevice(string path) =>
        path.Contains(@"ROOT#", StringComparison.OrdinalIgnoreCase)
        || path.Contains("Microsoft Keyboard RID", StringComparison.OrdinalIgnoreCase);

    private static string ExtractHardwarePrefix(string path)
    {
        // Group multi-collection composite USB devices (e.g. VID_258A&PID_010C&MI_00 and Col04) as 1 physical device
        int firstHash = path.IndexOf('#');
        if (firstHash < 0)
        {
            return path;
        }

        int secondHash = path.IndexOf('#', firstHash + 1);
        if (secondHash <= firstHash + 1)
        {
            return path;
        }

        string hwSegment = path[(firstHash + 1)..secondHash];
        int ampMi = hwSegment.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase);
        if (ampMi > 0)
        {
            hwSegment = hwSegment[..ampMi];
        }

        int ampCol = hwSegment.IndexOf("&Col", StringComparison.OrdinalIgnoreCase);
        if (ampCol > 0)
        {
            hwSegment = hwSegment[..ampCol];
        }

        return hwSegment;
    }

    private static string GetDevicePath(nint hDevice)
    {
        uint chars = 0;
        GetRawInputDeviceInfoW(hDevice, RIDI_DEVICENAME, null, ref chars);
        if (chars == 0 || chars > 1024)
        {
            return string.Empty;
        }

        var sb = new StringBuilder((int)chars + 2);
        uint actual = GetRawInputDeviceInfoW(hDevice, RIDI_DEVICENAME, sb, ref chars);
        return actual == uint.MaxValue ? string.Empty : sb.ToString();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        uint tid = _workerThreadId;
        if (tid != 0)
        {
            PostThreadMessageW(tid, WM_QUIT, 0, 0);
        }

        _keyArrivedSignal.Dispose();
    }
}
