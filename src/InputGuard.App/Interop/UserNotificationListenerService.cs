using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using InputGuard.Core.Productivity;

namespace InputGuard.App.Interop;

/// <summary>
/// Dual-engine Windows Toast Notification Subscriber (~0.00% idle CPU, 0 external NuGet dependencies):
/// 1. Subscribes to WinRT UserNotificationListener when packaged identity is available.
/// 2. Automatically runs a zero-allocation SQLite WAL-index header watcher on %LocalAppData%\Microsoft\Windows\Notifications\wpndatabase.db-shm
///    paired with inbox winsqlite3.dll (SQLITE_OPEN_READONLY) so standalone unpackaged InputGuard.exe reliably captures
///    every incoming system notification — INCLUDING when Windows Focus Assist / Do Not Disturb (Chế độ tập trung) is ON!
/// </summary>
public sealed class UserNotificationListenerService : IDisposable
{
    private const string ListenerClassName = "Windows.UI.Notifications.Management.UserNotificationListener";
    private const string XmlDocClassName = "Windows.Data.Xml.Dom.XmlDocument";
    private const string ToastFactoryClassName = "Windows.UI.Notifications.ToastNotification";
    private const string ToastManagerClassName = "Windows.UI.Notifications.ToastNotificationManager";
    private const string DiagnosticNotifierAppId = @"{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe";

    private static readonly Guid IidIUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IidIAgileObject = new("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90");
    private static readonly Guid IidListenerStatics = new("FF6123CF-4386-4AA3-B73D-B804E5B63B23");
    private static readonly Guid IidListener = new("62553E41-8A06-4CEF-8215-6033A5BE4B03");
    private static readonly Guid IidNotificationChangedHandler = new("10242902-B897-5507-9922-2C0A7D34464D");
    private static readonly Guid IidUserNotification = new("ADF7E52F-4E53-42D5-9C33-EB5EA515B23E");
    private static readonly Guid IidNotification = new("108037FE-EB76-4F82-97BC-DA07530A2E20");
    private static readonly Guid IidNotificationVisual = new("68835B8E-AA56-4E11-86D3-5F9A6957BC5B");
    private static readonly Guid IidNotificationBinding = new("F29E4B85-0370-4AD3-B4EA-DA9E35E7EABF");
    private static readonly Guid IidAdaptiveText = new("46D4A3BE-609A-4326-A40B-BFDE872034A3");

    private static readonly Guid IidXmlDocument = new("F7F3A506-1E87-42D6-BCFB-B8C809FA5494");
    private static readonly Guid IidXmlDocumentIo = new("6CD0E74E-EE65-4489-9EBF-CA43E87BA637");
    private static readonly Guid IidToastNotificationFactory = new("04124B20-82C6-4229-B109-FD9ED4662B53");
    private static readonly Guid IidToastManagerStatics = new("50AC103F-D235-4598-BBEF-98FE4D1A3AD4");
    private static readonly Guid IidToastNotifier = new("75927B93-03F3-41EC-91D3-6E5BAC1B38E7");

    private static readonly byte[] SqlQueryMaxArrivalUtf8 = Encoding.UTF8.GetBytes(
        "SELECT COALESCE(MAX([ArrivalTime]), 0) FROM [Notification] WHERE [Type] IN ('toast', 'badge');\0");

    private static readonly byte[] SqlQueryInitialBadgesUtf8 = Encoding.UTF8.GetBytes(
        "SELECT h.[PrimaryId], n.[Payload] " +
        "FROM [Notification] n " +
        "LEFT JOIN [NotificationHandler] h ON n.[HandlerId] = h.[RecordId] " +
        "WHERE n.[Type] = 'badge' AND n.[PayloadType] = 'Xml';\0");

    private static readonly byte[] SqlQueryNewToastsUtf8 = Encoding.UTF8.GetBytes(
        "SELECT n.[Id], n.[ArrivalTime], h.[PrimaryId], n.[Payload], h.[ParentId], " +
        "(SELECT a.[AssetValue] FROM [HandlerAssets] a WHERE a.[HandlerId] = h.[RecordId] AND a.[AssetKey] = 'IconUri' LIMIT 1) AS IconUri, " +
        "n.[Type], " +
        "COALESCE((SELECT CAST(s.[Value] AS INTEGER) FROM [HandlerSettings] s WHERE s.[HandlerId] = h.[RecordId] AND s.[SettingKey] = 's:toast' LIMIT 1), 1) AS ToastEnabled " +
        "FROM [Notification] n " +
        "LEFT JOIN [NotificationHandler] h ON n.[HandlerId] = h.[RecordId] " +
        "WHERE n.[Type] IN ('toast', 'badge') AND n.[PayloadType] = 'Xml' AND n.[ArrivalTime] >= ?1 " +
        "ORDER BY n.[ArrivalTime] ASC, n.[Order] ASC LIMIT 16;\0");

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryInterfaceDelegate(nint thisPtr, ref Guid iid, out nint ppv);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint AddRefReleaseDelegate(nint thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int TypedEventInvokeDelegate(nint thisPtr, nint sender, nint args);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPointerOutDelegate(nint thisPtr, out nint resultPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetInt32OutDelegate(nint thisPtr, out int value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetByUintDelegate(nint thisPtr, uint id, out nint resultPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AddEventHandlerDelegate(nint thisPtr, nint handlerPtr, out long token);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RemoveEventHandlerDelegate(nint thisPtr, long token);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VectorGetAtDelegate(nint thisPtr, uint index, out nint itemPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VectorGetSizeDelegate(nint thisPtr, out uint size);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetUintOutDelegate(nint thisPtr, out uint value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PassOnePtrDelegate(nint thisPtr, nint arg0);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateFromPtrDelegate(nint thisPtr, nint arg0, out nint resultPtr);

    private readonly NotificationFeedBuffer _feedBuffer;
    private readonly string _wpnDbPath;
    private readonly string _wpnShmPath;
    private readonly byte[] _wpnDbPathUtf8;

    private readonly object _walSync = new();
    private readonly HashSet<(long Id, long ArrivalTime)> _seenRows = new();
    private readonly Queue<(long Id, long ArrivalTime)> _seenOrderQueue = new();
    private readonly Dictionary<string, int> _lastBadgeValueByHandler = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _lastToastUtcByHandler = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _lastBadgeNotifyUtcByHandler = new(StringComparer.OrdinalIgnoreCase);
    private long _watermarkArrivalFileTime;
    private uint _lastWalChange;
    private uint _lastWalMxFrame;
    private uint _lastWalCksum;
    private long _lastDbFallbackTicks;
    private long _shmOpenedTickMs;

    private CancellationTokenSource? _walWatcherCts;
    private Task? _walWatcherTask;
    private Microsoft.Win32.SafeHandles.SafeFileHandle? _shmHandle;
    private bool _isDisposed;

    private nint _listenerPtr;
    private long _eventToken;
    private nint _sinkInstance;
    private nint _sinkVtable;
    private QueryInterfaceDelegate? _sinkQi;
    private AddRefReleaseDelegate? _sinkAddRef;
    private AddRefReleaseDelegate? _sinkRelease;
    private TypedEventInvokeDelegate? _sinkInvoke;

    public UserNotificationListenerService(NotificationFeedBuffer feedBuffer)
    {
        _feedBuffer = feedBuffer ?? throw new ArgumentNullException(nameof(feedBuffer));

        string notifDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "Windows",
            "Notifications");

        _wpnDbPath = Path.Combine(notifDir, "wpndatabase.db");
        _wpnShmPath = Path.Combine(notifDir, "wpndatabase.db-shm");
        _wpnDbPathUtf8 = Encoding.UTF8.GetBytes(_wpnDbPath + '\0');
    }

    public bool IsSystemListenerSubscribed { get; private set; }

    public bool IsWpnDatabaseWatcherActive => _walWatcherCts is { IsCancellationRequested: false };

    public event Action<IslandNotificationItem>? NotificationReceived;

    public void TryStart() => SyncRunningState(shouldListen: true);

    public void SyncRunningState(bool shouldListen)
    {
        if (_isDisposed)
        {
            return;
        }

        if (!shouldListen)
        {
            StopWalWatcher();
            return;
        }

        TryStartWinRtListener();

        // Always activate the read-only wpndatabase WAL-index watcher when unpackaged (or during Focus Assist)
        // so suppressed notifications in Focus Assist / Do Not Disturb are guaranteed to reach Dynamic Island.
        EnsureWalWatcherStarted();
    }

    /// <summary>
    /// Returns true when Windows Focus Assist / Do Not Disturb / Quiet Hours or Presentation Mode is currently suppressing OS popups.
    /// </summary>
    public static bool IsWindowsFocusAssistActive()
    {
        try
        {
            if (NativeMethods.SHQueryUserNotificationState(out int state) == 0)
            {
                return state is NativeMethods.QUNS_BUSY
                    or NativeMethods.QUNS_QUIET_TIME
                    or NativeMethods.QUNS_PRESENTATION_MODE
                    or NativeMethods.QUNS_RUNNING_D3D_FULL_SCREEN;
            }
        }
        catch
        {
            // Ignore shell query error
        }

        return false;
    }

    /// <summary>
    /// Dispatches a real silent Windows OS Toast notification through WpnUserService so the user can verify
    /// end-to-end that Windows Focus Assist suppresses the bottom-right popup while Dynamic Island displays it live.
    /// </summary>
    public static bool TrySendDiagnosticSystemToast(string headline, string detail, string? appId = null)
    {
        nint xmlClsHstr = 0;
        nint xmlDocUnk = 0;
        nint xmlDocIface = 0;
        nint xmlIoIface = 0;
        nint xmlPayloadHstr = 0;
        nint toastFacClsHstr = 0;
        nint toastFac = 0;
        nint toastNotif = 0;
        nint mgrClsHstr = 0;
        nint mgrStatics = 0;
        nint appIdHstr = 0;
        nint notifierUnk = 0;
        nint notifierIface = 0;

        try
        {
            string safeHeadline = System.Security.SecurityElement.Escape(headline) ?? "Kiểm tra Chế độ Tập trung";
            string safeDetail = System.Security.SecurityElement.Escape(detail) ?? "Thông báo hệ thống đã hiển thị mượt trên Dynamic Island!";
            string xml = $"<toast><visual><binding template='ToastGeneric'><text>{safeHeadline}</text><text>{safeDetail}</text></binding></visual><audio silent='true'/></toast>";

            if (NativeMethods.WindowsCreateString(XmlDocClassName, (uint)XmlDocClassName.Length, out xmlClsHstr) != 0) return false;
            if (NativeMethods.RoActivateInstance(xmlClsHstr, out xmlDocUnk) != 0 || xmlDocUnk == 0) return false;

            var qi = GetVTable<QueryInterfaceDelegate>(xmlDocUnk, 0);
            Guid iidDoc = IidXmlDocument;
            Guid iidIo = IidXmlDocumentIo;
            if (qi(xmlDocUnk, ref iidDoc, out xmlDocIface) != 0 || xmlDocIface == 0) return false;
            if (qi(xmlDocUnk, ref iidIo, out xmlIoIface) != 0 || xmlIoIface == 0) return false;

            if (NativeMethods.WindowsCreateString(xml, (uint)xml.Length, out xmlPayloadHstr) != 0) return false;
            if (GetVTable<PassOnePtrDelegate>(xmlIoIface, 6)(xmlIoIface, xmlPayloadHstr) != 0) return false;

            if (NativeMethods.WindowsCreateString(ToastFactoryClassName, (uint)ToastFactoryClassName.Length, out toastFacClsHstr) != 0) return false;
            Guid iidToastFac = IidToastNotificationFactory;
            if (NativeMethods.RoGetActivationFactory(toastFacClsHstr, ref iidToastFac, out toastFac) != 0 || toastFac == 0) return false;

            if (GetVTable<CreateFromPtrDelegate>(toastFac, 6)(toastFac, xmlDocIface, out toastNotif) != 0 || toastNotif == 0) return false;

            if (NativeMethods.WindowsCreateString(ToastManagerClassName, (uint)ToastManagerClassName.Length, out mgrClsHstr) != 0) return false;
            Guid iidMgr = IidToastManagerStatics;
            if (NativeMethods.RoGetActivationFactory(mgrClsHstr, ref iidMgr, out mgrStatics) != 0 || mgrStatics == 0) return false;

            string targetAppId = string.IsNullOrWhiteSpace(appId) ? DiagnosticNotifierAppId : appId;
            if (NativeMethods.WindowsCreateString(targetAppId, (uint)targetAppId.Length, out appIdHstr) != 0) return false;
            if (GetVTable<CreateFromPtrDelegate>(mgrStatics, 7)(mgrStatics, appIdHstr, out notifierUnk) != 0 || notifierUnk == 0) return false;

            Guid iidNotifier = IidToastNotifier;
            if (GetVTable<QueryInterfaceDelegate>(notifierUnk, 0)(notifierUnk, ref iidNotifier, out notifierIface) != 0 || notifierIface == 0) return false;

            return GetVTable<PassOnePtrDelegate>(notifierIface, 6)(notifierIface, toastNotif) == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (appIdHstr != 0) NativeMethods.WindowsDeleteString(appIdHstr);
            if (mgrClsHstr != 0) NativeMethods.WindowsDeleteString(mgrClsHstr);
            if (toastFacClsHstr != 0) NativeMethods.WindowsDeleteString(toastFacClsHstr);
            if (xmlPayloadHstr != 0) NativeMethods.WindowsDeleteString(xmlPayloadHstr);
            if (xmlClsHstr != 0) NativeMethods.WindowsDeleteString(xmlClsHstr);

            ReleaseComPtr(notifierIface);
            ReleaseComPtr(notifierUnk);
            ReleaseComPtr(mgrStatics);
            ReleaseComPtr(toastNotif);
            ReleaseComPtr(toastFac);
            ReleaseComPtr(xmlIoIface);
            ReleaseComPtr(xmlDocIface);
            ReleaseComPtr(xmlDocUnk);
        }
    }

    // ==================== ENGINE 2: ZERO-ALLOC WPN WAL-INDEX HEADER WATCHER ====================

    private void EnsureWalWatcherStarted()
    {
        lock (_walSync)
        {
            if (_walWatcherCts is { IsCancellationRequested: false })
            {
                return;
            }

            if (!File.Exists(_wpnDbPath))
            {
                return;
            }

            SeedInitialWatermarkSafe();

            var cts = new CancellationTokenSource();
            _walWatcherCts = cts;
            _walWatcherTask = Task.Run(() => RunWalWatcherLoopAsync(cts.Token));
        }
    }

    private void StopWalWatcher()
    {
        CancellationTokenSource? cts;
        Microsoft.Win32.SafeHandles.SafeFileHandle? shm;
        lock (_walSync)
        {
            cts = _walWatcherCts;
            _walWatcherCts = null;
            _walWatcherTask = null;
            shm = _shmHandle;
            _shmHandle = null;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { /* ignore */ }
            cts.Dispose();
        }

        shm?.Dispose();
    }

    private void SeedInitialWatermarkSafe()
    {
        long nowFt = DateTimeOffset.UtcNow.ToFileTime();
        long dbMaxFt = QueryMaxToastArrivalTimeSafe();
        _watermarkArrivalFileTime = dbMaxFt > 0
            ? Math.Max(nowFt - TimeSpan.FromSeconds(2).Ticks, dbMaxFt + 1)
            : nowFt;

        SeedInitialBadgeStatesSafe();

        if (TryReadConsistentWalHeader(out uint chg, out uint mx, out uint cksum))
        {
            _lastWalChange = chg;
            _lastWalMxFrame = mx;
            _lastWalCksum = cksum;
        }
        else if (File.Exists(_wpnDbPath))
        {
            _lastDbFallbackTicks = File.GetLastWriteTimeUtc(_wpnDbPath).Ticks;
        }
    }

    private void SeedInitialBadgeStatesSafe()
    {
        nint db = 0;
        nint stmt = 0;
        try
        {
            if (NativeMethods.sqlite3_open_v2(_wpnDbPathUtf8, out db, NativeMethods.SQLITE_OPEN_READONLY, 0) != NativeMethods.SQLITE_OK || db == 0)
            {
                return;
            }

            _ = NativeMethods.sqlite3_busy_timeout(db, 100);
            if (NativeMethods.sqlite3_prepare_v2(db, SqlQueryInitialBadgesUtf8, -1, out stmt, 0) != NativeMethods.SQLITE_OK || stmt == 0)
            {
                return;
            }

            while (NativeMethods.sqlite3_step(stmt) == NativeMethods.SQLITE_ROW)
            {
                nint primPtr = NativeMethods.sqlite3_column_text(stmt, 0);
                string? primaryId = primPtr != 0 ? Marshal.PtrToStringUTF8(primPtr) : null;
                if (string.IsNullOrWhiteSpace(primaryId) || WpnToastPayloadParser.IsSelfApplicationId(primaryId))
                {
                    continue;
                }

                int blobLen = NativeMethods.sqlite3_column_bytes(stmt, 1);
                nint blobPtr = NativeMethods.sqlite3_column_blob(stmt, 1);
                if (blobLen is <= 0 or > 2048 || blobPtr == 0)
                {
                    continue;
                }

                byte[] rented = ArrayPool<byte>.Shared.Rent(blobLen);
                try
                {
                    Marshal.Copy(blobPtr, rented, 0, blobLen);
                    if (WpnToastPayloadParser.TryParseBadgeValue(rented.AsSpan(0, blobLen), out int count))
                    {
                        _lastBadgeValueByHandler[primaryId] = count;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }
        catch
        {
            // Best-effort baseline seed
        }
        finally
        {
            if (stmt != 0) _ = NativeMethods.sqlite3_finalize(stmt);
            if (db != 0) _ = NativeMethods.sqlite3_close_v2(db);
        }
    }

    private async Task RunWalWatcherLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(600));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                InspectWalAndDispatchNewToasts();
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    private void InspectWalAndDispatchNewToasts()
    {
        try
        {
            if (TryReadConsistentWalHeader(out uint chg, out uint mx, out uint cksum))
            {
                if (chg == _lastWalChange && mx == _lastWalMxFrame && cksum == _lastWalCksum)
                {
                    return; // 0.00% CPU fast-path: zero database activity since last check
                }

                if (TryReadNewToastRowsFromSqlite())
                {
                    _lastWalChange = chg;
                    _lastWalMxFrame = mx;
                    _lastWalCksum = cksum;
                }
            }
            else if (File.Exists(_wpnDbPath))
            {
                long writeTicks = File.GetLastWriteTimeUtc(_wpnDbPath).Ticks;
                if (writeTicks == _lastDbFallbackTicks)
                {
                    return;
                }

                if (TryReadNewToastRowsFromSqlite())
                {
                    _lastDbFallbackTicks = writeTicks;
                }
            }
        }
        catch
        {
            // Never fault background watcher loop
        }
    }

    /// <summary>
    /// Reads the two mirrored 48-byte WalIndexHdr blocks from wpndatabase.db-shm into stack memory (0 heap allocation).
    /// Returns true only when both copies match (guaranteeing no torn write by WpnUserService).
    /// </summary>
    private bool TryReadConsistentWalHeader(out uint iChange, out uint mxFrame, out uint cksum0)
    {
        iChange = 0;
        mxFrame = 0;
        cksum0 = 0;

        try
        {
            // Periodically reopen -shm handle so WpnUserService restarts/WAL checkpoints cannot leave a stale deleted inode
            long nowTicksMs = Environment.TickCount64;
            if (_shmHandle is not null && nowTicksMs - _shmOpenedTickMs > 15_000)
            {
                _shmHandle.Dispose();
                _shmHandle = null;
            }

            if (_shmHandle is null || _shmHandle.IsInvalid || _shmHandle.IsClosed)
            {
                if (!File.Exists(_wpnShmPath))
                {
                    return false;
                }

                _shmHandle = File.OpenHandle(
                    _wpnShmPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                _shmOpenedTickMs = nowTicksMs;
            }

            Span<byte> hdr = stackalloc byte[96];
            int read = RandomAccess.Read(_shmHandle, hdr, fileOffset: 0);
            if (read < 96)
            {
                _shmHandle.Dispose();
                _shmHandle = null;
                return false;
            }

            // Verify atomic consistency between copy 1 [0..48] and copy 2 [48..96]
            if (!hdr[..48].SequenceEqual(hdr.Slice(48, 48)))
            {
                return false;
            }

            iChange = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(8, 4));
            mxFrame = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(16, 4));
            cksum0 = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(40, 4));
            return true;
        }
        catch
        {
            _shmHandle?.Dispose();
            _shmHandle = null;
            return false;
        }
    }

    private long QueryMaxToastArrivalTimeSafe()
    {
        nint db = 0;
        nint stmt = 0;
        try
        {
            if (NativeMethods.sqlite3_open_v2(_wpnDbPathUtf8, out db, NativeMethods.SQLITE_OPEN_READONLY, 0) != NativeMethods.SQLITE_OK || db == 0)
            {
                return 0;
            }

            _ = NativeMethods.sqlite3_busy_timeout(db, 100);
            if (NativeMethods.sqlite3_prepare_v2(db, SqlQueryMaxArrivalUtf8, -1, out stmt, 0) != NativeMethods.SQLITE_OK || stmt == 0)
            {
                return 0;
            }

            if (NativeMethods.sqlite3_step(stmt) == NativeMethods.SQLITE_ROW)
            {
                return NativeMethods.sqlite3_column_int64(stmt, 0);
            }

            return 0;
        }
        catch
        {
            return 0;
        }
        finally
        {
            if (stmt != 0) _ = NativeMethods.sqlite3_finalize(stmt);
            if (db != 0) _ = NativeMethods.sqlite3_close_v2(db);
        }
    }

    private bool TryReadNewToastRowsFromSqlite()
    {
        nint db = 0;
        nint stmt = 0;
        try
        {
            if (NativeMethods.sqlite3_open_v2(_wpnDbPathUtf8, out db, NativeMethods.SQLITE_OPEN_READONLY, 0) != NativeMethods.SQLITE_OK || db == 0)
            {
                return false;
            }

            _ = NativeMethods.sqlite3_busy_timeout(db, 120);
            if (NativeMethods.sqlite3_prepare_v2(db, SqlQueryNewToastsUtf8, -1, out stmt, 0) != NativeMethods.SQLITE_OK || stmt == 0)
            {
                return false;
            }

            long queryFloor = _watermarkArrivalFileTime;
            _ = NativeMethods.sqlite3_bind_int64(stmt, 1, queryFloor);

            long nowFileTime = DateTimeOffset.UtcNow.ToFileTime();
            long maxAgeTicks = TimeSpan.FromSeconds(45).Ticks; // 100ns ticks (identical unit to FILETIME)

            while (NativeMethods.sqlite3_step(stmt) == NativeMethods.SQLITE_ROW)
            {
                long rowId = NativeMethods.sqlite3_column_int64(stmt, 0);
                long arrivalFt = NativeMethods.sqlite3_column_int64(stmt, 1);

                var rowKey = (rowId, arrivalFt);
                if (_seenRows.Contains(rowKey))
                {
                    continue;
                }

                RecordSeenRow(rowKey);
                if (arrivalFt > _watermarkArrivalFileTime)
                {
                    _watermarkArrivalFileTime = arrivalFt;
                }

                // Skip stale historical syncs older than 45 seconds
                if (arrivalFt > 0 && (nowFileTime - arrivalFt) > maxAgeTicks)
                {
                    continue;
                }

                nint primIdPtr = NativeMethods.sqlite3_column_text(stmt, 2);
                string? primaryId = primIdPtr != 0 ? Marshal.PtrToStringUTF8(primIdPtr) : null;

                nint parentIdPtr = NativeMethods.sqlite3_column_text(stmt, 4);
                string? parentId = parentIdPtr != 0 ? Marshal.PtrToStringUTF8(parentIdPtr) : null;

                nint assetIconPtr = NativeMethods.sqlite3_column_text(stmt, 5);
                string? assetIconUri = assetIconPtr != 0 ? Marshal.PtrToStringUTF8(assetIconPtr) : null;

                nint rowTypePtr = NativeMethods.sqlite3_column_text(stmt, 6);
                string rowType = rowTypePtr != 0 ? (Marshal.PtrToStringUTF8(rowTypePtr) ?? "toast") : "toast";

                long toastEnabledSetting = NativeMethods.sqlite3_column_int64(stmt, 7);

                int blobLen = NativeMethods.sqlite3_column_bytes(stmt, 3);
                nint blobPtr = NativeMethods.sqlite3_column_blob(stmt, 3);
                if (blobLen <= 0 || blobLen > WpnToastPayloadParser.MaxXmlPayloadBytes || blobPtr == 0)
                {
                    continue;
                }

                byte[] rented = ArrayPool<byte>.Shared.Rent(blobLen);
                try
                {
                    Marshal.Copy(blobPtr, rented, 0, blobLen);
                    ReadOnlySpan<byte> utf8Span = rented.AsSpan(0, blobLen);

                    if (string.Equals(rowType, "badge", StringComparison.OrdinalIgnoreCase))
                    {
                        HandleWpnBadgeRow(utf8Span, primaryId, parentId, assetIconUri, toastEnabledSetting == 0);
                        continue;
                    }

                    if (WpnToastPayloadParser.TryParseToastXml(
                        utf8Span,
                        primaryId,
                        out string appName,
                        out string title,
                        out string body,
                        out string? appLogoUri,
                        out string? previewImageUri))
                    {
                        string handlerKey = string.IsNullOrWhiteSpace(primaryId) ? appName : primaryId;
                        _lastToastUtcByHandler[handlerKey] = DateTimeOffset.UtcNow;

                        string? iconSrc = !string.IsNullOrWhiteSpace(appLogoUri)
                            ? appLogoUri
                            : (!string.IsNullOrWhiteSpace(assetIconUri) ? assetIconUri : primaryId);
                        string? fallbackSrc = !string.IsNullOrWhiteSpace(primaryId) ? primaryId : parentId;

                        if (_feedBuffer.TryAccept(
                            appName,
                            title,
                            body,
                            out var accepted,
                            iconSource: iconSrc,
                            fallbackIconSource: fallbackSrc,
                            previewImageSource: previewImageUri) && accepted is not null)
                        {
                            NotificationReceived?.Invoke(accepted);
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (stmt != 0) _ = NativeMethods.sqlite3_finalize(stmt);
            if (db != 0) _ = NativeMethods.sqlite3_close_v2(db);
        }
    }

    private void HandleWpnBadgeRow(
        ReadOnlySpan<byte> utf8Span,
        string? primaryId,
        string? parentId,
        string? assetIconUri,
        bool isToastDisabledInWindows)
    {
        if (string.IsNullOrWhiteSpace(primaryId) || WpnToastPayloadParser.IsSelfApplicationId(primaryId))
        {
            return;
        }

        if (!WpnToastPayloadParser.TryParseBadgeValue(utf8Span, out int badgeCount))
        {
            return;
        }

        int prevCount = _lastBadgeValueByHandler.TryGetValue(primaryId, out int existing) ? existing : 0;
        _lastBadgeValueByHandler[primaryId] = badgeCount;

        if (badgeCount <= 0)
        {
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_lastToastUtcByHandler.TryGetValue(primaryId, out var lastToastAt)
            && (now - lastToastAt).TotalSeconds < 2.8)
        {
            return;
        }

        bool increased = badgeCount > prevCount;
        bool staleSameCountRefresh = isToastDisabledInWindows
            && (!_lastBadgeNotifyUtcByHandler.TryGetValue(primaryId, out var prevNotify) || (now - prevNotify).TotalSeconds >= 8.0);

        if (!increased && !staleSameCountRefresh)
        {
            return;
        }

        _lastBadgeNotifyUtcByHandler[primaryId] = now;
        string appName = WpnToastPayloadParser.FormatToastAppName(primaryId);
        string? iconSrc = !string.IsNullOrWhiteSpace(assetIconUri) ? assetIconUri : primaryId;
        string? fallbackSrc = !string.IsNullOrWhiteSpace(primaryId) ? primaryId : parentId;

        string headline = increased
            ? $"Có tin nhắn mới ({badgeCount} chưa đọc)"
            : $"Cập nhật tin nhắn ({badgeCount} chưa đọc)";
        string detail = isToastDisabledInWindows
            ? "Thông báo nền của ứng dụng đang tắt banner Windows — chạm hoặc mở ứng dụng để xem"
            : string.Empty;

        if (_feedBuffer.TryAccept(
            appName,
            headline,
            detail,
            out var accepted,
            iconSource: iconSrc,
            fallbackIconSource: fallbackSrc) && accepted is not null)
        {
            NotificationReceived?.Invoke(accepted);
        }
    }

    private void RecordSeenRow((long Id, long ArrivalTime) key)
    {
        if (_seenRows.Add(key))
        {
            _seenOrderQueue.Enqueue(key);
            while (_seenOrderQueue.Count > 64)
            {
                var oldest = _seenOrderQueue.Dequeue();
                _seenRows.Remove(oldest);
            }
        }
    }

    // ==================== ENGINE 1: PACKAGED WINRT USERNOTIFICATIONLISTENER ====================

    private void TryStartWinRtListener()
    {
        if (_listenerPtr != 0)
        {
            return;
        }

        nint statics = 0;
        nint currentUnk = 0;
        try
        {
            if (NativeMethods.WindowsCreateString(ListenerClassName, (uint)ListenerClassName.Length, out nint clsHstr) != 0)
            {
                return;
            }

            try
            {
                Guid staticsIid = IidListenerStatics;
                if (NativeMethods.RoGetActivationFactory(clsHstr, ref staticsIid, out statics) != 0 || statics == 0)
                {
                    return;
                }
            }
            finally
            {
                if (clsHstr != 0) NativeMethods.WindowsDeleteString(clsHstr);
            }

            if (GetVTable<GetPointerOutDelegate>(statics, 6)(statics, out currentUnk) != 0 || currentUnk == 0)
            {
                return;
            }

            var qi = GetVTable<QueryInterfaceDelegate>(currentUnk, 0);
            Guid listenerIid = IidListener;
            if (qi(currentUnk, ref listenerIid, out nint listenerTyped) != 0 || listenerTyped == 0)
            {
                return;
            }

            if (GetVTable<GetInt32OutDelegate>(listenerTyped, 7)(listenerTyped, out int access) != 0 || access != 1)
            {
                ReleaseComPtr(listenerTyped);
                return;
            }

            EnsureSinkAllocated();
            int hrAdd = GetVTable<AddEventHandlerDelegate>(listenerTyped, 8)(listenerTyped, _sinkInstance, out _eventToken);
            if (hrAdd == 0 && _eventToken != 0)
            {
                _listenerPtr = listenerTyped;
                IsSystemListenerSubscribed = true;
            }
            else
            {
                ReleaseComPtr(listenerTyped);
            }
        }
        catch
        {
            IsSystemListenerSubscribed = false;
        }
        finally
        {
            ReleaseComPtr(currentUnk);
            ReleaseComPtr(statics);
        }
    }

    private void EnsureSinkAllocated()
    {
        if (_sinkInstance != 0) return;

        _sinkQi = static (nint thisPtr, ref Guid riid, out nint ppv) =>
        {
            if (riid == IidIUnknown || riid == IidIAgileObject || riid == IidNotificationChangedHandler)
            {
                ppv = thisPtr;
                return 0;
            }

            ppv = 0;
            return unchecked((int)0x80004002);
        };
        _sinkAddRef = static _ => 1;
        _sinkRelease = static _ => 1;
        _sinkInvoke = OnNotificationChangedComCallback;

        _sinkVtable = Marshal.AllocHGlobal(IntPtr.Size * 4);
        Marshal.WriteIntPtr(_sinkVtable, 0 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_sinkQi));
        Marshal.WriteIntPtr(_sinkVtable, 1 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_sinkAddRef));
        Marshal.WriteIntPtr(_sinkVtable, 2 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_sinkRelease));
        Marshal.WriteIntPtr(_sinkVtable, 3 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_sinkInvoke));

        _sinkInstance = Marshal.AllocHGlobal(IntPtr.Size);
        Marshal.WriteIntPtr(_sinkInstance, _sinkVtable);
    }

    private int OnNotificationChangedComCallback(nint thisPtr, nint sender, nint argsPtr)
    {
        if (argsPtr == 0 || _listenerPtr == 0)
        {
            return 0;
        }

        try
        {
            if (GetVTable<GetInt32OutDelegate>(argsPtr, 6)(argsPtr, out int kind) == 0
                && kind == 0
                && GetVTable<GetUintOutDelegate>(argsPtr, 7)(argsPtr, out uint notifId) == 0
                && notifId != 0)
            {
                TryReadSingleNotification(notifId);
            }
        }
        catch
        {
            // Never throw across COM boundary
        }

        return 0;
    }

    private void TryReadSingleNotification(uint notifId)
    {
        if (_listenerPtr == 0) return;

        nint userNotifUnk = 0;
        nint userNotifIface = 0;
        nint notifUnk = 0;
        nint notifIface = 0;
        nint visualUnk = 0;
        nint visualIface = 0;
        nint bindingsVec = 0;
        nint firstBindUnk = 0;
        nint firstBindIface = 0;
        nint textsVec = 0;

        try
        {
            if (GetVTable<GetByUintDelegate>(_listenerPtr, 11)(_listenerPtr, notifId, out userNotifUnk) != 0 || userNotifUnk == 0) return;

            Guid unIid = IidUserNotification;
            if (GetVTable<QueryInterfaceDelegate>(userNotifUnk, 0)(userNotifUnk, ref unIid, out userNotifIface) != 0 || userNotifIface == 0) return;
            if (GetVTable<GetPointerOutDelegate>(userNotifIface, 6)(userNotifIface, out notifUnk) != 0 || notifUnk == 0) return;

            Guid nIid = IidNotification;
            if (GetVTable<QueryInterfaceDelegate>(notifUnk, 0)(notifUnk, ref nIid, out notifIface) != 0 || notifIface == 0) return;
            if (GetVTable<GetPointerOutDelegate>(notifIface, 8)(notifIface, out visualUnk) != 0 || visualUnk == 0) return;

            Guid vIid = IidNotificationVisual;
            if (GetVTable<QueryInterfaceDelegate>(visualUnk, 0)(visualUnk, ref vIid, out visualIface) != 0 || visualIface == 0) return;
            if (GetVTable<GetPointerOutDelegate>(visualIface, 8)(visualIface, out bindingsVec) != 0 || bindingsVec == 0) return;
            if (GetVTable<VectorGetSizeDelegate>(bindingsVec, 7)(bindingsVec, out uint bCount) != 0 || bCount == 0) return;
            if (GetVTable<VectorGetAtDelegate>(bindingsVec, 6)(bindingsVec, 0, out firstBindUnk) != 0 || firstBindUnk == 0) return;

            Guid bIid = IidNotificationBinding;
            if (GetVTable<QueryInterfaceDelegate>(firstBindUnk, 0)(firstBindUnk, ref bIid, out firstBindIface) != 0 || firstBindIface == 0) return;
            if (GetVTable<GetPointerOutDelegate>(firstBindIface, 11)(firstBindIface, out textsVec) != 0 || textsVec == 0) return;
            if (GetVTable<VectorGetSizeDelegate>(textsVec, 7)(textsVec, out uint tCount) != 0 || tCount == 0) return;

            var lines = new List<string>((int)Math.Min(tCount, 4));
            for (uint i = 0; i < Math.Min(tCount, 4); i++)
            {
                if (GetVTable<VectorGetAtDelegate>(textsVec, 6)(textsVec, i, out nint tUnk) == 0 && tUnk != 0)
                {
                    nint tIface = 0;
                    nint txtHstr = 0;
                    try
                    {
                        Guid tIid = IidAdaptiveText;
                        if (GetVTable<QueryInterfaceDelegate>(tUnk, 0)(tUnk, ref tIid, out tIface) == 0 && tIface != 0
                            && GetVTable<GetPointerOutDelegate>(tIface, 6)(tIface, out txtHstr) == 0)
                        {
                            string s = ReadHString(txtHstr).Trim();
                            if (s.Length > 0) lines.Add(s);
                        }
                    }
                    finally
                    {
                        if (txtHstr != 0) NativeMethods.WindowsDeleteString(txtHstr);
                        ReleaseComPtr(tIface);
                        ReleaseComPtr(tUnk);
                    }
                }
            }

            if (lines.Count > 0)
            {
                string title = lines[0];
                string body = lines.Count > 1 ? string.Join(" • ", lines.Skip(1)) : string.Empty;
                if (_feedBuffer.TryAccept("Hệ thống", title, body, out var item) && item is not null)
                {
                    NotificationReceived?.Invoke(item);
                }
            }
        }
        finally
        {
            ReleaseComPtr(textsVec);
            ReleaseComPtr(firstBindIface);
            ReleaseComPtr(firstBindUnk);
            ReleaseComPtr(bindingsVec);
            ReleaseComPtr(visualIface);
            ReleaseComPtr(visualUnk);
            ReleaseComPtr(notifIface);
            ReleaseComPtr(notifUnk);
            ReleaseComPtr(userNotifIface);
            ReleaseComPtr(userNotifUnk);
        }
    }

    private static string ReadHString(nint hstr)
    {
        if (hstr == 0) return string.Empty;
        nint buf = NativeMethods.WindowsGetStringRawBuffer(hstr, out uint len);
        return buf != 0 && len > 0 ? Marshal.PtrToStringUni(buf, (int)len) ?? string.Empty : string.Empty;
    }

    private static TDelegate GetVTable<TDelegate>(nint comPtr, int slotIndex) where TDelegate : Delegate
    {
        nint vtable = Marshal.ReadIntPtr(comPtr);
        nint methodPtr = Marshal.ReadIntPtr(vtable, slotIndex * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<TDelegate>(methodPtr);
    }

    private static void ReleaseComPtr(nint ptr)
    {
        if (ptr == 0) return;
        try { GetVTable<AddRefReleaseDelegate>(ptr, 2)(ptr); } catch { /* ignore */ }
    }

    public void Dispose()
    {
        _isDisposed = true;
        StopWalWatcher();

        if (_listenerPtr != 0)
        {
            if (_eventToken != 0)
            {
                try { GetVTable<RemoveEventHandlerDelegate>(_listenerPtr, 9)(_listenerPtr, _eventToken); } catch { /* ignore */ }
            }

            ReleaseComPtr(_listenerPtr);
            _listenerPtr = 0;
            _eventToken = 0;
        }

        if (_sinkInstance != 0)
        {
            Marshal.FreeHGlobal(_sinkInstance);
            _sinkInstance = 0;
        }

        if (_sinkVtable != 0)
        {
            Marshal.FreeHGlobal(_sinkVtable);
            _sinkVtable = 0;
        }
    }
}
