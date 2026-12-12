using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InputGuard.Core.Productivity;

namespace InputGuard.App.Interop;

public readonly record struct MediaTimelineSnapshot(
    TimeSpan StartTime,
    TimeSpan EndTime,
    TimeSpan Position,
    DateTimeOffset LastUpdatedUtc,
    bool IsSupported);

/// <summary>
/// Event-driven WinRT COM client for Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.
/// Uses an agile unmanaged COM event sink (0% idle CPU, zero polling) and decodes album art thumbnails
/// at 96px width (~36 KB RAM) only when the active track changes.
/// </summary>
public sealed class GlobalMediaSessionService : IDisposable
{
    private const string SessionManagerClassName = "Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager";

    private static readonly Guid IidIUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IidIAgileObject = new("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90");
    private static readonly Guid IidAsyncInfo = new("00000036-0000-0000-C000-000000000046");
    private static readonly Guid IidIStream = new("0000000C-0000-0000-C000-000000000046");

    private static readonly Guid IidManagerStatics = new("2050C4EE-11A0-57DE-AED7-C97C70338245");
    private static readonly Guid IidManager = new("CACE8EAC-E86E-504A-AB31-5FF8FF1BCE49");
    private static readonly Guid IidSession = new("7148C835-9B14-5AE2-AB85-DC9B1C14E1A8");
    private static readonly Guid IidMediaProperties = new("68856CF6-ADB4-54B2-AC16-05837907ACB6");
    private static readonly Guid IidPlaybackInfo = new("94B4B6CF-E8BA-51AD-87A7-C10ADE106127");
    private static readonly Guid IidTimelineProperties = new("EDE34136-6F25-588D-8ECF-EA5B6735AAA5");
    private static readonly Guid IidStreamRef = new("33EE3134-1DD6-4E3A-8067-D1C162E8642B");

    // Parameterized TypedEventHandler IIDs for GSMTC
    private static readonly Guid IidCurrentSessionChangedHandler = new("228BD0ED-1FA2-5E9B-A6EC-42566173103B");
    private static readonly Guid IidSessionsChangedHandler = new("2E2A8630-DC8C-530A-9746-BC984D4B029E");
    private static readonly Guid IidPlaybackInfoChangedHandler = new("2BDF1426-D41F-5896-897F-EFC0B0FA7392");
    private static readonly Guid IidMediaPropertiesChangedHandler = new("0F2CE2B7-AFA7-5ED0-8CB6-8C40CF9B3A5F");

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
    private delegate int GetInt64OutDelegate(nint thisPtr, out long value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SeekPositionDelegate(nint thisPtr, long requestedPlaybackPositionTicks, out nint asyncOp);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AddEventHandlerDelegate(nint thisPtr, nint handlerPtr, out long token);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RemoveEventHandlerDelegate(nint thisPtr, long token);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAsyncStatusDelegate(nint thisPtr, out int status);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CloseAsyncDelegate(nint thisPtr);

    private readonly object _sync = new();
    private nint _managerPtr;
    private long _currentSessionChangedToken;
    private long _sessionsChangedToken;

    private nint _subscribedSessionPtr;
    private long _playbackChangedToken;
    private long _mediaPropsChangedToken;

    private nint _eventSinkInstance;
    private nint _eventSinkVtable;
    private QueryInterfaceDelegate? _sinkQi;
    private AddRefReleaseDelegate? _sinkAddRef;
    private AddRefReleaseDelegate? _sinkRelease;
    private TypedEventInvokeDelegate? _sinkInvoke;

    private CancellationTokenSource? _coalesceCts;
    private bool _disposed;

    private string _cachedArtKey = string.Empty;
    private ImageSource? _cachedAlbumArt;
    private MediaPlaybackSnapshot _currentSnapshot = MediaPlaybackSnapshot.Empty;

    public event Action<MediaPlaybackSnapshot, ImageSource?>? MediaChanged;

    public MediaPlaybackSnapshot CurrentSnapshot => _currentSnapshot;

    public ImageSource? CurrentAlbumArt => _cachedAlbumArt;

    public async Task InitializeAsync()
    {
        if (_disposed || _managerPtr != 0)
        {
            return;
        }

        EnsureEventSinkAllocated();

        nint statics = 0;
        nint reqAsync = 0;
        nint mgrUnk = 0;
        try
        {
            statics = ActivateStatics(SessionManagerClassName, IidManagerStatics);
            if (statics == 0)
            {
                return;
            }

            // slot 6: RequestAsync()
            var req = GetVTable<GetPointerOutDelegate>(statics, 6);
            if (req(statics, out reqAsync) != 0 || reqAsync == 0)
            {
                return;
            }

            mgrUnk = await AwaitWinRtPointerAsync(reqAsync);
            if (mgrUnk == 0 || _disposed)
            {
                return;
            }

            var qi = GetVTable<QueryInterfaceDelegate>(mgrUnk, 0);
            Guid mgrIid = IidManager;
            if (qi(mgrUnk, ref mgrIid, out nint mgrTyped) != 0 || mgrTyped == 0)
            {
                return;
            }

            _managerPtr = mgrTyped;

            // slot 8: add_CurrentSessionChanged, slot 10: add_SessionsChanged
            var addCurrent = GetVTable<AddEventHandlerDelegate>(_managerPtr, 8);
            var addSessions = GetVTable<AddEventHandlerDelegate>(_managerPtr, 10);
            addCurrent(_managerPtr, _eventSinkInstance, out _currentSessionChangedToken);
            addSessions(_managerPtr, _eventSinkInstance, out _sessionsChangedToken);

            await RefreshCurrentSessionAsync();
        }
        catch
        {
            // Media control unavailable on stripped OS SKUs
        }
        finally
        {
            ReleaseComPtr(mgrUnk);
            ReleaseComPtr(reqAsync);
            ReleaseComPtr(statics);
        }
    }

    public Task TogglePlayPauseAsync() => InvokeSessionTransportCommandAsync(slotIndex: 20);

    public Task SkipNextAsync() => InvokeSessionTransportCommandAsync(slotIndex: 16);

    public Task SkipPreviousAsync() => InvokeSessionTransportCommandAsync(slotIndex: 17);

    public MediaTimelineSnapshot ReadCurrentTimeline()
    {
        nint sessionPtr = AcquireCurrentSessionInterface();
        if (sessionPtr == 0)
        {
            return default;
        }

        nint tlUnk = 0;
        nint tlIface = 0;
        try
        {
            // slot 8: GetTimelineProperties()
            var getTl = GetVTable<GetPointerOutDelegate>(sessionPtr, 8);
            if (getTl(sessionPtr, out tlUnk) != 0 || tlUnk == 0)
            {
                return default;
            }

            var qi = GetVTable<QueryInterfaceDelegate>(tlUnk, 0);
            Guid tlIid = IidTimelineProperties;
            if (qi(tlUnk, ref tlIid, out tlIface) != 0 || tlIface == 0)
            {
                return default;
            }

            GetVTable<GetInt64OutDelegate>(tlIface, 6)(tlIface, out long startTicks);
            GetVTable<GetInt64OutDelegate>(tlIface, 7)(tlIface, out long endTicks);
            GetVTable<GetInt64OutDelegate>(tlIface, 10)(tlIface, out long posTicks);
            GetVTable<GetInt64OutDelegate>(tlIface, 11)(tlIface, out long updatedFileTime);

            TimeSpan start = TimeSpan.FromTicks(Math.Max(0L, startTicks));
            TimeSpan end = TimeSpan.FromTicks(Math.Max(0L, endTicks));
            TimeSpan pos = TimeSpan.FromTicks(Math.Clamp(posTicks, 0L, Math.Max(0L, endTicks)));
            DateTimeOffset updatedUtc = updatedFileTime > 0
                ? DateTimeOffset.FromFileTime(updatedFileTime).ToUniversalTime()
                : DateTimeOffset.UtcNow;

            bool supported = end > start && end.TotalSeconds >= 1.0;
            return new MediaTimelineSnapshot(start, end, pos, updatedUtc, supported);
        }
        catch
        {
            return default;
        }
        finally
        {
            ReleaseComPtr(tlIface);
            ReleaseComPtr(tlUnk);
            ReleaseComPtr(sessionPtr);
        }
    }

    public async Task SeekToPositionAsync(TimeSpan position)
    {
        nint sessionPtr = AcquireCurrentSessionInterface();
        if (sessionPtr == 0)
        {
            return;
        }

        nint asyncOp = 0;
        try
        {
            long ticks = Math.Max(0L, position.Ticks);
            // slot 24: TryChangePlaybackPositionAsync(Int64 requestedPlaybackPositionTicks)
            var seek = GetVTable<SeekPositionDelegate>(sessionPtr, 24);
            if (seek(sessionPtr, ticks, out asyncOp) == 0 && asyncOp != 0)
            {
                await AwaitWinRtVoidOrBoolAsync(asyncOp);
            }
        }
        catch
        {
            // Ignore transient seek errors
        }
        finally
        {
            ReleaseComPtr(asyncOp);
            ReleaseComPtr(sessionPtr);
        }

        ScheduleCoalescedRefresh(80);
    }

    public Task SeekByOffsetAsync(TimeSpan delta)
    {
        MediaTimelineSnapshot tl = ReadCurrentTimeline();
        if (!tl.IsSupported)
        {
            return Task.CompletedTask;
        }

        TimeSpan effectivePos = tl.Position;
        if (_currentSnapshot.IsPlaying)
        {
            TimeSpan elapsedSinceUpdate = DateTimeOffset.UtcNow - tl.LastUpdatedUtc;
            if (elapsedSinceUpdate > TimeSpan.Zero && elapsedSinceUpdate < TimeSpan.FromHours(4))
            {
                effectivePos += elapsedSinceUpdate;
            }
        }

        TimeSpan target = effectivePos + delta;
        if (target < tl.StartTime) target = tl.StartTime;
        if (target > tl.EndTime) target = tl.EndTime;
        return SeekToPositionAsync(target);
    }

    private async Task InvokeSessionTransportCommandAsync(int slotIndex)
    {
        nint sessionPtr = AcquireCurrentSessionInterface();
        if (sessionPtr == 0)
        {
            return;
        }

        nint asyncOp = 0;
        try
        {
            var invoke = GetVTable<GetPointerOutDelegate>(sessionPtr, slotIndex);
            if (invoke(sessionPtr, out asyncOp) == 0 && asyncOp != 0)
            {
                await AwaitWinRtVoidOrBoolAsync(asyncOp);
            }
        }
        catch
        {
            // Ignore transient transport errors
        }
        finally
        {
            ReleaseComPtr(asyncOp);
            ReleaseComPtr(sessionPtr);
        }

        ScheduleCoalescedRefresh(60);
    }

    private void ScheduleCoalescedRefresh(int delayMs = 120)
    {
        if (_disposed)
        {
            return;
        }

        CancellationToken token;
        lock (_sync)
        {
            _coalesceCts?.Cancel();
            _coalesceCts?.Dispose();
            _coalesceCts = new CancellationTokenSource();
            token = _coalesceCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token);
                if (!token.IsCancellationRequested && !_disposed)
                {
                    await RefreshCurrentSessionAsync();
                }
            }
            catch (OperationCanceledException)
            {
                // Coalesced into newer event
            }
        }, token);
    }

    private async Task RefreshCurrentSessionAsync()
    {
        if (_disposed || _managerPtr == 0)
        {
            return;
        }

        nint sessionIface = AcquireCurrentSessionInterface();
        UpdateSubscribedSessionEvents(sessionIface);

        if (sessionIface == 0)
        {
            _currentSnapshot = MediaPlaybackSnapshot.Empty;
            _cachedArtKey = string.Empty;
            _cachedAlbumArt = null;
            MediaChanged?.Invoke(_currentSnapshot, null);
            return;
        }

        nint playbackInfoUnk = 0;
        nint playbackInfoIface = 0;
        nint propsAsync = 0;
        nint propsUnk = 0;
        nint propsIface = 0;
        nint aumidHstr = 0;
        nint titleHstr = 0;
        nint artistHstr = 0;
        nint thumbRefPtr = 0;

        try
        {
            // slot 6: get_SourceAppUserModelId
            var getAppId = GetVTable<GetPointerOutDelegate>(sessionIface, 6);
            getAppId(sessionIface, out aumidHstr);
            string appName = MediaPlaybackSnapshot.FormatSourceAppName(ReadHString(aumidHstr));

            // slot 9: GetPlaybackInfo -> PlaybackStatus (4 = Playing, 5 = Paused)
            bool isPlaying = false;
            var getPbInfo = GetVTable<GetPointerOutDelegate>(sessionIface, 9);
            if (getPbInfo(sessionIface, out playbackInfoUnk) == 0 && playbackInfoUnk != 0)
            {
                var pbQi = GetVTable<QueryInterfaceDelegate>(playbackInfoUnk, 0);
                Guid pbIid = IidPlaybackInfo;
                if (pbQi(playbackInfoUnk, ref pbIid, out playbackInfoIface) == 0 && playbackInfoIface != 0)
                {
                    // slot 7: get_PlaybackStatus
                    var getStatus = GetVTable<GetInt32OutDelegate>(playbackInfoIface, 7);
                    if (getStatus(playbackInfoIface, out int pbStatus) == 0)
                    {
                        isPlaying = pbStatus == 4; // GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing = 4
                    }
                }
            }

            // slot 7: TryGetMediaPropertiesAsync()
            string title = string.Empty;
            string artist = string.Empty;
            var tryGetProps = GetVTable<GetPointerOutDelegate>(sessionIface, 7);
            if (tryGetProps(sessionIface, out propsAsync) == 0 && propsAsync != 0)
            {
                propsUnk = await AwaitWinRtPointerAsync(propsAsync);
                if (propsUnk != 0)
                {
                    var pQi = GetVTable<QueryInterfaceDelegate>(propsUnk, 0);
                    Guid pIid = IidMediaProperties;
                    if (pQi(propsUnk, ref pIid, out propsIface) == 0 && propsIface != 0)
                    {
                        // slot 6: get_Title, slot 9: get_Artist, slot 15: get_Thumbnail
                        GetVTable<GetPointerOutDelegate>(propsIface, 6)(propsIface, out titleHstr);
                        GetVTable<GetPointerOutDelegate>(propsIface, 9)(propsIface, out artistHstr);
                        GetVTable<GetPointerOutDelegate>(propsIface, 15)(propsIface, out thumbRefPtr);

                        title = ReadHString(titleHstr).Trim();
                        artist = ReadHString(artistHstr).Trim();
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(title))
            {
                _currentSnapshot = MediaPlaybackSnapshot.Empty;
                MediaChanged?.Invoke(_currentSnapshot, null);
                return;
            }

            string artCacheKey = $"{appName}|{title}|{artist}";
            if (!string.Equals(artCacheKey, _cachedArtKey, StringComparison.Ordinal))
            {
                _cachedArtKey = artCacheKey;
                _cachedAlbumArt = thumbRefPtr != 0
                    ? await TryDecodeThumbnail96PxAsync(thumbRefPtr)
                    : null;
            }

            _currentSnapshot = new MediaPlaybackSnapshot(
                HasActiveSession: true,
                IsPlaying: isPlaying,
                Title: title,
                Artist: string.IsNullOrWhiteSpace(artist) ? appName : artist,
                SourceAppName: appName,
                CanPlayPause: true,
                CanSkipNext: true,
                CanSkipPrevious: true);

            MediaChanged?.Invoke(_currentSnapshot, _cachedAlbumArt);
        }
        catch
        {
            // Ignore transient media session read errors
        }
        finally
        {
            ReleaseComPtr(thumbRefPtr);
            DeleteHString(artistHstr);
            DeleteHString(titleHstr);
            DeleteHString(aumidHstr);
            ReleaseComPtr(propsIface);
            ReleaseComPtr(propsUnk);
            ReleaseComPtr(propsAsync);
            ReleaseComPtr(playbackInfoIface);
            ReleaseComPtr(playbackInfoUnk);
            ReleaseComPtr(sessionIface);
        }
    }

    private nint AcquireCurrentSessionInterface()
    {
        if (_managerPtr == 0)
        {
            return 0;
        }

        nint sesUnk = 0;
        try
        {
            // slot 6: GetCurrentSession()
            var getCur = GetVTable<GetPointerOutDelegate>(_managerPtr, 6);
            if (getCur(_managerPtr, out sesUnk) != 0 || sesUnk == 0)
            {
                return 0;
            }

            var qi = GetVTable<QueryInterfaceDelegate>(sesUnk, 0);
            Guid iid = IidSession;
            return qi(sesUnk, ref iid, out nint sesTyped) == 0 ? sesTyped : 0;
        }
        finally
        {
            ReleaseComPtr(sesUnk);
        }
    }

    private void UpdateSubscribedSessionEvents(nint currentSessionIface)
    {
        lock (_sync)
        {
            if (_subscribedSessionPtr == currentSessionIface)
            {
                return;
            }

            UnsubscribeSessionEventsUnsafe();

            if (currentSessionIface != 0)
            {
                // AddRef to hold session pointer safely for remove_* later
                GetVTable<AddRefReleaseDelegate>(currentSessionIface, 1)(currentSessionIface);
                _subscribedSessionPtr = currentSessionIface;

                // slot 27: add_PlaybackInfoChanged, slot 29: add_MediaPropertiesChanged
                GetVTable<AddEventHandlerDelegate>(_subscribedSessionPtr, 27)(_subscribedSessionPtr, _eventSinkInstance, out _playbackChangedToken);
                GetVTable<AddEventHandlerDelegate>(_subscribedSessionPtr, 29)(_subscribedSessionPtr, _eventSinkInstance, out _mediaPropsChangedToken);
            }
        }
    }

    private void UnsubscribeSessionEventsUnsafe()
    {
        if (_subscribedSessionPtr != 0)
        {
            try
            {
                if (_playbackChangedToken != 0)
                {
                    GetVTable<RemoveEventHandlerDelegate>(_subscribedSessionPtr, 28)(_subscribedSessionPtr, _playbackChangedToken);
                }

                if (_mediaPropsChangedToken != 0)
                {
                    GetVTable<RemoveEventHandlerDelegate>(_subscribedSessionPtr, 30)(_subscribedSessionPtr, _mediaPropsChangedToken);
                }
            }
            catch
            {
                // Ignore stale session removal errors
            }

            ReleaseComPtr(_subscribedSessionPtr);
            _subscribedSessionPtr = 0;
            _playbackChangedToken = 0;
            _mediaPropsChangedToken = 0;
        }
    }

    private static async Task<ImageSource?> TryDecodeThumbnail96PxAsync(nint streamRefUnk)
    {
        nint iStreamRef = 0;
        nint openAsync = 0;
        nint rasPtr = 0;
        System.Runtime.InteropServices.ComTypes.IStream? comStream = null;

        try
        {
            var qi = GetVTable<QueryInterfaceDelegate>(streamRefUnk, 0);
            Guid refIid = IidStreamRef;
            if (qi(streamRefUnk, ref refIid, out iStreamRef) != 0 || iStreamRef == 0)
            {
                return null;
            }

            // slot 6: OpenReadAsync()
            var openRead = GetVTable<GetPointerOutDelegate>(iStreamRef, 6);
            if (openRead(iStreamRef, out openAsync) != 0 || openAsync == 0)
            {
                return null;
            }

            rasPtr = await AwaitWinRtPointerAsync(openAsync);
            if (rasPtr == 0)
            {
                return null;
            }

            Guid istreamGuid = IidIStream;
            if (NativeMethods.CreateStreamOverRandomAccessStream(rasPtr, ref istreamGuid, out comStream) != 0 || comStream is null)
            {
                return null;
            }

            using var ms = new MemoryStream(16_384);
            byte[] chunk = new byte[8_192];
            nint pcbRead = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                while (ms.Length < 2_097_152)
                {
                    comStream.Read(chunk, chunk.Length, pcbRead);
                    int n = Marshal.ReadInt32(pcbRead);
                    if (n <= 0)
                    {
                        break;
                    }

                    ms.Write(chunk, 0, n);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(pcbRead);
            }

            if (ms.Length == 0)
            {
                return null;
            }

            ms.Position = 0;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 96; // Low-RAM 96px thumbnail (~36 KB)
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (comStream is not null)
            {
                try { Marshal.ReleaseComObject(comStream); } catch { /* ignore */ }
            }

            ReleaseComPtr(rasPtr);
            ReleaseComPtr(openAsync);
            ReleaseComPtr(iStreamRef);
        }
    }

    private void EnsureEventSinkAllocated()
    {
        if (_eventSinkInstance != 0)
        {
            return;
        }

        _sinkQi = SinkQueryInterface;
        _sinkAddRef = static _ => 1;
        _sinkRelease = static _ => 1;
        _sinkInvoke = (_, _, _) =>
        {
            ScheduleCoalescedRefresh();
            return 0;
        };

        _eventSinkVtable = Marshal.AllocHGlobal(IntPtr.Size * 4);
        Marshal.WriteIntPtr(_eventSinkVtable, 0 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_sinkQi));
        Marshal.WriteIntPtr(_eventSinkVtable, 1 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_sinkAddRef));
        Marshal.WriteIntPtr(_eventSinkVtable, 2 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_sinkRelease));
        Marshal.WriteIntPtr(_eventSinkVtable, 3 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_sinkInvoke));

        _eventSinkInstance = Marshal.AllocHGlobal(IntPtr.Size);
        Marshal.WriteIntPtr(_eventSinkInstance, _eventSinkVtable);
    }

    private static int SinkQueryInterface(nint thisPtr, ref Guid riid, out nint ppv)
    {
        if (riid == IidIUnknown
            || riid == IidIAgileObject
            || riid == IidCurrentSessionChangedHandler
            || riid == IidSessionsChangedHandler
            || riid == IidPlaybackInfoChangedHandler
            || riid == IidMediaPropertiesChangedHandler)
        {
            ppv = thisPtr;
            return 0;
        }

        ppv = 0;
        return unchecked((int)0x80004002); // E_NOINTERFACE
    }

    private static async Task<nint> AwaitWinRtPointerAsync(nint asyncOp)
    {
        nint asyncInfo = 0;
        try
        {
            var qi = GetVTable<QueryInterfaceDelegate>(asyncOp, 0);
            Guid iid = IidAsyncInfo;
            if (qi(asyncOp, ref iid, out asyncInfo) != 0 || asyncInfo == 0)
            {
                return 0;
            }

            var getStatus = GetVTable<GetAsyncStatusDelegate>(asyncInfo, 7);
            var close = GetVTable<CloseAsyncDelegate>(asyncInfo, 10);

            for (int spin = 0; spin < 120; spin++)
            {
                if (getStatus(asyncInfo, out int st) != 0)
                {
                    return 0;
                }

                if (st == 1)
                {
                    var getResults = GetVTable<GetPointerOutDelegate>(asyncOp, 8);
                    int hr = getResults(asyncOp, out nint val);
                    close(asyncInfo);
                    return hr == 0 ? val : 0;
                }

                if (st is 2 or 3)
                {
                    close(asyncInfo);
                    return 0;
                }

                await Task.Delay(18);
            }

            return 0;
        }
        finally
        {
            ReleaseComPtr(asyncInfo);
        }
    }

    private static async Task AwaitWinRtVoidOrBoolAsync(nint asyncOp)
    {
        nint asyncInfo = 0;
        try
        {
            var qi = GetVTable<QueryInterfaceDelegate>(asyncOp, 0);
            Guid iid = IidAsyncInfo;
            if (qi(asyncOp, ref iid, out asyncInfo) != 0 || asyncInfo == 0)
            {
                return;
            }

            var getStatus = GetVTable<GetAsyncStatusDelegate>(asyncInfo, 7);
            var close = GetVTable<CloseAsyncDelegate>(asyncInfo, 10);

            for (int spin = 0; spin < 60; spin++)
            {
                if (getStatus(asyncInfo, out int st) != 0 || st != 0)
                {
                    close(asyncInfo);
                    return;
                }

                await Task.Delay(15);
            }
        }
        finally
        {
            ReleaseComPtr(asyncInfo);
        }
    }

    private static nint ActivateStatics(string className, Guid iid)
    {
        if (NativeMethods.WindowsCreateString(className, (uint)className.Length, out nint hstr) != 0)
        {
            return 0;
        }

        try
        {
            return NativeMethods.RoGetActivationFactory(hstr, ref iid, out nint factory) == 0 ? factory : 0;
        }
        finally
        {
            if (hstr != 0) NativeMethods.WindowsDeleteString(hstr);
        }
    }

    private static string ReadHString(nint hstr)
    {
        if (hstr == 0) return string.Empty;
        nint buf = NativeMethods.WindowsGetStringRawBuffer(hstr, out uint len);
        return buf != 0 && len > 0 ? Marshal.PtrToStringUni(buf, (int)len) ?? string.Empty : string.Empty;
    }

    private static void DeleteHString(nint hstr)
    {
        if (hstr != 0) NativeMethods.WindowsDeleteString(hstr);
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
        if (_disposed) return;
        _disposed = true;

        lock (_sync)
        {
            _coalesceCts?.Cancel();
            _coalesceCts?.Dispose();
            _coalesceCts = null;
            UnsubscribeSessionEventsUnsafe();
        }

        if (_managerPtr != 0)
        {
            try
            {
                if (_currentSessionChangedToken != 0)
                {
                    GetVTable<RemoveEventHandlerDelegate>(_managerPtr, 9)(_managerPtr, _currentSessionChangedToken);
                }

                if (_sessionsChangedToken != 0)
                {
                    GetVTable<RemoveEventHandlerDelegate>(_managerPtr, 11)(_managerPtr, _sessionsChangedToken);
                }
            }
            catch
            {
                // Ignore shutdown teardown errors
            }

            ReleaseComPtr(_managerPtr);
            _managerPtr = 0;
        }

        if (_eventSinkInstance != 0)
        {
            Marshal.FreeHGlobal(_eventSinkInstance);
            _eventSinkInstance = 0;
        }

        if (_eventSinkVtable != 0)
        {
            Marshal.FreeHGlobal(_eventSinkVtable);
            _eventSinkVtable = 0;
        }
    }
}
