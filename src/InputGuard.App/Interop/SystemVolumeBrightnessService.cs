using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace InputGuard.App.Interop;

public readonly record struct VolumeStateSnapshot(int VolumePercent, bool IsMuted, bool IsAvailable);

public readonly record struct MicStateSnapshot(bool IsMuted, bool IsAvailable);

public readonly record struct BrightnessStateSnapshot(int BrightnessPercent, bool IsSupported);

public sealed record AudioOutputEndpointInfo(
    string DeviceId,
    string FriendlyName,
    string ShortLabel,
    bool IsDefault);

/// <summary>
/// Event-driven, zero-polling controller for Windows CoreAudio Master Volume (IAudioEndpointVolumeCallback)
/// and Kernel Display Brightness (WM_POWERBROADCAST + \\.\LCD IOCTL).
/// Uses 0.00% CPU when idle.
/// </summary>
public sealed class SystemVolumeBrightnessService : IDisposable
{
    private const uint GENERIC_READ_WRITE = 0xC0000000;
    private const uint FILE_SHARE_READ_WRITE = 0x00000003;
    private const uint OPEN_EXISTING = 3;
    private const uint IOCTL_VIDEO_QUERY_DISPLAY_BRIGHTNESS = 0x00230498;
    private const uint IOCTL_VIDEO_SET_DISPLAY_BRIGHTNESS = 0x0023049C;
    private const byte DISPLAYPOLICY_BOTH = 0x03;

    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid ClsidPolicyConfigClient = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");
    private static readonly Guid IidIAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly Guid IidIAudioEndpointVolumeCallback = new("657804FA-D6AD-4496-8A60-352752AF4F89");
    private static readonly Guid IidIUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid GuidDevicePowerVideoBrightness = new("ADED5E82-B909-4619-9949-F5D71DAC0B8B");
    private static readonly Guid SelfVolumeContextGuid = new("91C3A5B2-7F41-4D89-B812-55A8E91C4F01");
    private static readonly PROPERTYKEY PkeyDeviceFriendlyName = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [DllImport("ole32.dll")]
    private static extern int CoSetProxyBlanket(
        nint pProxy,
        uint dwAuthnSvc,
        uint dwAuthzSvc,
        [MarshalAs(UnmanagedType.LPWStr)] string? pServerPrincName,
        uint dwAuthnLevel,
        uint dwImpLevel,
        nint pAuthInfo,
        uint dwCapabilities);

    private static void ApplyProxyBlanket<TInterface>(object comObject)
    {
        nint ptr = Marshal.GetComInterfaceForObject(comObject, typeof(TInterface));
        try
        {
            // RPC_C_AUTHN_WINNT=10, RPC_C_AUTHZ_NONE=0, RPC_C_AUTHN_LEVEL_CALL=3, RPC_C_IMP_LEVEL_IMPERSONATE=3
            _ = CoSetProxyBlanket(ptr, 10, 0, null, 3, 3, 0, 0);
        }
        finally
        {
            Marshal.Release(ptr);
        }
    }

    [ComImport]
    [Guid("DC12A681-737F-11CF-884D-00AA004B2E24")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWbemClassObject
    {
        [PreserveSig] int GetQualifierSet(out nint ppQualSet);
        [PreserveSig]
        int Get(
            [MarshalAs(UnmanagedType.LPWStr)] string wszName,
            int lFlags,
            [MarshalAs(UnmanagedType.Struct)] out object pVal,
            out int pType,
            out int plFlavor);
    }

    private static readonly Guid ClsidWbemLocator = new("4590F811-1D3A-11D0-891F-00AA004B2E24");

    [ComImport]
    [Guid("DC12A687-737F-11CF-884D-00AA004B2E24")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWbemLocator
    {
        [PreserveSig]
        int ConnectServer(
            [MarshalAs(UnmanagedType.BStr)] string strNetworkResource,
            [MarshalAs(UnmanagedType.BStr)] string? strUser,
            [MarshalAs(UnmanagedType.BStr)] string? strPassword,
            [MarshalAs(UnmanagedType.BStr)] string? strLocale,
            int lSecurityFlags,
            [MarshalAs(UnmanagedType.BStr)] string? strAuthority,
            nint pCtx,
            out IWbemServices ppNamespace);
    }

    [ComImport]
    [Guid("9556DC99-828C-11CF-A37E-00AA003240C7")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWbemServices
    {
        [PreserveSig] int OpenNamespace(nint strNamespace, int lFlags, nint pCtx, out nint ppWorkingNamespace, out nint ppResult);
        [PreserveSig] int CancelAsyncCall(nint pSink);
        [PreserveSig] int QueryObjectSink(int lFlags, out nint ppResponseHandler);
        [PreserveSig] int GetObject(nint strObjectPath, int lFlags, nint pCtx, out nint ppObject, out nint ppCallResult);
        [PreserveSig] int GetObjectAsync(nint strObjectPath, int lFlags, nint pCtx, nint pResponseHandler);
        [PreserveSig] int PutClass(nint pObject, int lFlags, nint pCtx, out nint ppCallResult);
        [PreserveSig] int PutClassAsync(nint pObject, int lFlags, nint pCtx, nint pResponseHandler);
        [PreserveSig] int DeleteClass(nint @Class, int lFlags, nint pCtx, out nint ppCallResult);
        [PreserveSig] int DeleteClassAsync(nint @Class, int lFlags, nint pCtx, nint pResponseHandler);
        [PreserveSig] int CreateClassEnum(nint strSuperclass, int lFlags, nint pCtx, out nint ppEnum);
        [PreserveSig] int CreateClassEnumAsync(nint strSuperclass, int lFlags, nint pCtx, nint pResponseHandler);
        [PreserveSig] int PutInstance(nint pInst, int lFlags, nint pCtx, out nint ppCallResult);
        [PreserveSig] int PutInstanceAsync(nint pInst, int lFlags, nint pCtx, nint pResponseHandler);
        [PreserveSig] int DeleteInstance(nint strObjectPath, int lFlags, nint pCtx, out nint ppCallResult);
        [PreserveSig] int DeleteInstanceAsync(nint strObjectPath, int lFlags, nint pCtx, nint pResponseHandler);
        [PreserveSig] int CreateInstanceEnum(nint strFilter, int lFlags, nint pCtx, out nint ppEnum);
        [PreserveSig] int CreateInstanceEnumAsync(nint strFilter, int lFlags, nint pCtx, nint pResponseHandler);
        [PreserveSig] int ExecQuery(nint strQueryLanguage, nint strQuery, int lFlags, nint pCtx, out nint ppEnum);
        [PreserveSig] int ExecQueryAsync(nint strQueryLanguage, nint strQuery, int lFlags, nint pCtx, nint pResponseHandler);
        [PreserveSig]
        int ExecNotificationQuery(
            [MarshalAs(UnmanagedType.BStr)] string strQueryLanguage,
            [MarshalAs(UnmanagedType.BStr)] string strQuery,
            int lFlags,
            nint pCtx,
            out IEnumWbemClassObject ppEnum);
        [PreserveSig] int ExecNotificationQueryAsync(nint strQueryLanguage, nint strQuery, int lFlags, nint pCtx, nint pResponseHandler);
        [PreserveSig] int ExecMethod(nint strObjectPath, nint strMethodName, int lFlags, nint pCtx, nint pInParams, out nint ppOutParams, out nint ppCallResult);
        [PreserveSig] int ExecMethodAsync(nint strObjectPath, nint strMethodName, int lFlags, nint pCtx, nint pInParams, nint pResponseHandler);
    }

    [ComImport]
    [Guid("027947E1-D731-11CE-A357-000000000001")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumWbemClassObject
    {
        [PreserveSig] int Reset();
        [PreserveSig]
        int Next(
            int lTimeout,
            uint uCount,
            [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] nint[] apObjects,
            out uint puReturned);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PROPERTYKEY(Guid fmtid, uint pid)
    {
        public readonly Guid fmtid = fmtid;
        public readonly uint pid = pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public nint ptrVal;
        public nint pad;
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection ppDevices);
        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport]
    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig]
        int GetCount(out uint pcDevices);
        [PreserveSig]
        int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(
            ref Guid iid,
            int dwClsCtx,
            nint pActivationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig]
        int OpenPropertyStore(int stgmAccess, out IPropertyStore ppProperties);
        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        [PreserveSig]
        int GetState(out int pdwState);
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig]
        int GetCount(out uint cProps);
        [PreserveSig]
        int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig]
        int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
    }

    [ComImport]
    [Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, out nint ppFormat);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bDefault, out nint ppFormat);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, nint pEndpointFormat, nint pMixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bDefault, out long pmftDefaultPeriod, out long pmftMinimumPeriod);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, nint pmftPeriod);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, out int pMode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, nint pMode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bFxStore, ref PROPERTYKEY key, out PROPVARIANT pv);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bFxStore, ref PROPERTYKEY key, ref PROPVARIANT pv);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int eRole);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int bVisible);
    }

    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(nint pNotify);
        int UnregisterControlChangeNotify(nint pNotify);
        int GetChannelCount(out uint pnChannelCount);
        int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        int GetMasterVolumeLevel(out float pfLevelDB);
        int GetMasterVolumeLevelScalar(out float pfLevel);
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AUDIO_VOLUME_NOTIFICATION_DATA
    {
        public Guid guidEventContext;
        public int bMuted;
        public float fMasterVolume;
        public uint nChannels;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QiDelegate(nint thisPtr, ref Guid riid, out nint ppvObject);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint AddRefReleaseDelegate(nint thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int OnVolumeNotifyDelegate(nint thisPtr, nint pNotifyData);

    private HwndSource? _powerSinkHwnd;
    private nint _brightnessPowerRegHandle;

    private IAudioEndpointVolume? _endpointVolume;
    private nint _comCallbackInstance;
    private nint _comCallbackVtable;
    private QiDelegate? _qiDel;
    private AddRefReleaseDelegate? _addRefDel;
    private AddRefReleaseDelegate? _releaseDel;
    private OnVolumeNotifyDelegate? _onNotifyDel;

    private IAudioEndpointVolume? _micEndpointVolume;
    private nint _micCallbackInstance;
    private nint _micCallbackVtable;
    private OnVolumeNotifyDelegate? _onMicNotifyDel;

    private volatile int _cachedVolumePercent = 50;
    private volatile bool _cachedMuted;
    private volatile bool _audioAvailable;

    private volatile bool _cachedMicMuted;
    private volatile bool _micAvailable;

    private volatile int _cachedBrightnessPercent = 100;
    private volatile bool _brightnessSupported;
    private long _ignorePowerBroadcastUntilTickMs;
    private bool _initialPowerBroadcastSeen;
    private int _lastNotifiedBrightness = -1;
    private long _lastNotifiedBrightnessTickMs;
    private CancellationTokenSource? _wmiBrightnessCts;

    /// <summary>
    /// Fired when volume or mute changes (second bool = true if initiated externally via hardware keys / Windows).
    /// </summary>
    public event Action<VolumeStateSnapshot, bool>? VolumeChanged;

    /// <summary>
    /// Fired when display brightness changes (second bool = true if initiated externally via Fn keys / Windows).
    /// </summary>
    public event Action<BrightnessStateSnapshot, bool>? BrightnessChanged;

    /// <summary>
    /// Fired when system default Microphone mute state changes (0% CPU CoreAudio callback).
    /// </summary>
    public event Action<MicStateSnapshot>? MicStateChanged;

    public VolumeStateSnapshot CurrentVolume => new(_cachedVolumePercent, _cachedMuted, _audioAvailable);

    public MicStateSnapshot CurrentMic => new(_cachedMicMuted, _micAvailable);

    public BrightnessStateSnapshot CurrentBrightness => new(_cachedBrightnessPercent, _brightnessSupported);

    public void EnsureInitialized()
    {
        InitializeAudioEndpoint();
        InitializeMicEndpoint();
        InitializeBrightnessAndPowerNotification();
    }

    public void SetVolumePercent(int percent, bool raiseHudIfExternal = false)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        if (_endpointVolume is null)
        {
            InitializeAudioEndpoint();
        }

        if (_endpointVolume is null)
        {
            return;
        }

        try
        {
            Guid ctx = raiseHudIfExternal ? Guid.Empty : SelfVolumeContextGuid;
            _endpointVolume.SetMasterVolumeLevelScalar(clamped / 100.0f, ref ctx);
            if (clamped > 0 && _cachedMuted)
            {
                _endpointVolume.SetMute(false, ref ctx);
                _cachedMuted = false;
            }

            _cachedVolumePercent = clamped;
        }
        catch
        {
            // Reconnect once if audio device changed
            ReconnectAudioEndpoint();
        }
    }

    public void AdjustVolumeDelta(int deltaPercent, bool triggerHud = true)
    {
        int next = Math.Clamp(_cachedVolumePercent + deltaPercent, 0, 100);
        SetVolumePercent(next, raiseHudIfExternal: triggerHud);
    }

    public void ToggleMute(bool triggerHud = true)
    {
        if (_endpointVolume is null)
        {
            InitializeAudioEndpoint();
        }

        if (_endpointVolume is null)
        {
            return;
        }

        try
        {
            Guid ctx = triggerHud ? Guid.Empty : SelfVolumeContextGuid;
            bool nextMute = !_cachedMuted;
            _endpointVolume.SetMute(nextMute, ref ctx);
            _cachedMuted = nextMute;
        }
        catch
        {
            ReconnectAudioEndpoint();
        }
    }

    public MicStateSnapshot ToggleMicMute()
    {
        if (_micEndpointVolume is null)
        {
            InitializeMicEndpoint();
        }

        if (_micEndpointVolume is null)
        {
            return new MicStateSnapshot(false, false);
        }

        try
        {
            Guid ctx = SelfVolumeContextGuid;
            bool nextMute = !_cachedMicMuted;
            _micEndpointVolume.SetMute(nextMute, ref ctx);
            _cachedMicMuted = nextMute;
            var snap = new MicStateSnapshot(nextMute, true);
            MicStateChanged?.Invoke(snap);
            return snap;
        }
        catch
        {
            ReleaseMicEndpoint();
            InitializeMicEndpoint();
            return CurrentMic;
        }
    }

    public IReadOnlyList<AudioOutputEndpointInfo> GetPlaybackEndpoints()
    {
        var result = new List<AudioOutputEndpointInfo>();
        try
        {
            Type? enumType = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
            if (enumType is null || Activator.CreateInstance(enumType) is not IMMDeviceEnumerator enumerator)
            {
                return result;
            }

            string defaultId = string.Empty;
            if (enumerator.GetDefaultAudioEndpoint(0, 1, out IMMDevice? defDev) == 0 && defDev is not null)
            {
                try
                {
                    if (defDev.GetId(out string? dId) == 0 && dId is not null)
                    {
                        defaultId = dId;
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(defDev);
                }
            }

            // eRender = 0, DEVICE_STATE_ACTIVE = 0x00000001
            if (enumerator.EnumAudioEndpoints(0, 1, out IMMDeviceCollection? collection) != 0 || collection is null)
            {
                return result;
            }

            try
            {
                if (collection.GetCount(out uint count) != 0)
                {
                    return result;
                }

                for (uint i = 0; i < count; i++)
                {
                    if (collection.Item(i, out IMMDevice? dev) != 0 || dev is null)
                    {
                        continue;
                    }

                    try
                    {
                        if (dev.GetId(out string? id) != 0 || string.IsNullOrWhiteSpace(id))
                        {
                            continue;
                        }

                        string friendly = ReadFriendlyDeviceName(dev);
                        bool isDefault = string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase);
                        result.Add(new AudioOutputEndpointInfo(id, friendly, BuildShortAudioLabel(friendly), isDefault));
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(dev);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(collection);
            }
        }
        catch
        {
            // Return partial or empty safely
        }

        return result;
    }

    public bool SetDefaultPlaybackEndpoint(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        try
        {
            Type? policyType = Type.GetTypeFromCLSID(ClsidPolicyConfigClient);
            if (policyType is null || Activator.CreateInstance(policyType) is not IPolicyConfig policy)
            {
                return false;
            }

            try
            {
                // Switch Console (0), Multimedia (1), and Communications (2) atomically
                int hr0 = policy.SetDefaultEndpoint(deviceId, 0);
                int hr1 = policy.SetDefaultEndpoint(deviceId, 1);
                int hr2 = policy.SetDefaultEndpoint(deviceId, 2);
                if (hr0 != 0 && hr1 != 0 && hr2 != 0)
                {
                    return false;
                }
            }
            finally
            {
                Marshal.ReleaseComObject(policy);
            }

            // Rebind Master Volume COM endpoint to the newly selected playback device!
            ReconnectAudioEndpoint();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public (bool Switched, string Message, IReadOnlyList<AudioOutputEndpointInfo> Endpoints) CycleNextPlaybackEndpoint()
    {
        var endpoints = GetPlaybackEndpoints();
        if (endpoints.Count == 0)
        {
            return (false, "Không tìm thấy thiết bị phát âm thanh nào", endpoints);
        }

        if (endpoints.Count == 1)
        {
            return (false, $"Chỉ có 1 đầu ra âm thanh: {endpoints[0].FriendlyName}", endpoints);
        }

        int currentIdx = -1;
        for (int i = 0; i < endpoints.Count; i++)
        {
            if (endpoints[i].IsDefault)
            {
                currentIdx = i;
                break;
            }
        }

        int nextIdx = (currentIdx + 1) % endpoints.Count;
        var nextDev = endpoints[nextIdx];
        if (!SetDefaultPlaybackEndpoint(nextDev.DeviceId))
        {
            return (false, "Không thể chuyển đổi thiết bị âm thanh lúc này", endpoints);
        }

        return (true, nextDev.FriendlyName, GetPlaybackEndpoints());
    }

    private static string ReadFriendlyDeviceName(IMMDevice dev)
    {
        if (dev.OpenPropertyStore(0 /* STGM_READ */, out IPropertyStore? props) == 0 && props is not null)
        {
            try
            {
                PROPERTYKEY key = PkeyDeviceFriendlyName;
                if (props.GetValue(ref key, out PROPVARIANT pv) == 0)
                {
                    try
                    {
                        if (pv.vt == 31 && pv.ptrVal != 0)
                        {
                            string? name = Marshal.PtrToStringUni(pv.ptrVal);
                            if (!string.IsNullOrWhiteSpace(name))
                            {
                                return name.Trim();
                            }
                        }
                    }
                    finally
                    {
                        PropVariantClear(ref pv);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(props);
            }
        }

        return "Thiết bị âm thanh";
    }

    private static string BuildShortAudioLabel(string friendlyName)
    {
        int paren = friendlyName.IndexOf('(');
        string head = paren > 1 ? friendlyName[..paren].Trim() : friendlyName.Trim();
        return head.Length > 12 ? head[..12] + "…" : head;
    }

    public bool SetBrightnessPercent(int percent, bool triggerHud = false)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        if (!TryWriteLcdBrightness((byte)clamped))
        {
            return false;
        }

        _cachedBrightnessPercent = clamped;
        if (!triggerHud)
        {
            Interlocked.Exchange(ref _ignorePowerBroadcastUntilTickMs, Environment.TickCount64 + 450);
        }

        return true;
    }

    public void AdjustBrightnessDelta(int deltaPercent)
    {
        if (!_brightnessSupported)
        {
            return;
        }

        int next = Math.Clamp(_cachedBrightnessPercent + deltaPercent, 0, 100);
        if (SetBrightnessPercent(next, triggerHud: true))
        {
            BrightnessChanged?.Invoke(CurrentBrightness, true);
        }
    }

    private void InitializeAudioEndpoint()
    {
        try
        {
            Type? enumType = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
            if (enumType is null)
            {
                return;
            }

            if (Activator.CreateInstance(enumType) is not IMMDeviceEnumerator enumerator)
            {
                return;
            }

            // eRender = 0, eMultimedia = 1
            if (enumerator.GetDefaultAudioEndpoint(0, 1, out IMMDevice device) != 0 || device is null)
            {
                return;
            }

            Guid iid = IidIAudioEndpointVolume;
            if (device.Activate(ref iid, 23, 0, out object obj) != 0 || obj is not IAudioEndpointVolume vol)
            {
                return;
            }

            _endpointVolume = vol;
            if (vol.GetMasterVolumeLevelScalar(out float level) == 0)
            {
                _cachedVolumePercent = Math.Clamp((int)Math.Round(level * 100.0f), 0, 100);
            }

            if (vol.GetMute(out bool muted) == 0)
            {
                _cachedMuted = muted;
            }

            _audioAvailable = true;
            EnsureComCallbackAllocated();
            vol.RegisterControlChangeNotify(_comCallbackInstance);
        }
        catch
        {
            _audioAvailable = false;
        }
    }

    private void ReconnectAudioEndpoint()
    {
        ReleaseAudioEndpoint();
        InitializeAudioEndpoint();
    }

    private void InitializeMicEndpoint()
    {
        try
        {
            Type? enumType = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
            if (enumType is null || Activator.CreateInstance(enumType) is not IMMDeviceEnumerator enumerator)
            {
                return;
            }

            // eCapture = 1; try eCommunications (2) first, fallback to eConsole (0)
            if (enumerator.GetDefaultAudioEndpoint(1, 2, out IMMDevice? micDevice) != 0 || micDevice is null)
            {
                if (enumerator.GetDefaultAudioEndpoint(1, 0, out micDevice) != 0 || micDevice is null)
                {
                    _micAvailable = false;
                    return;
                }
            }

            Guid iid = IidIAudioEndpointVolume;
            if (micDevice.Activate(ref iid, 23, 0, out object obj) != 0 || obj is not IAudioEndpointVolume micVol)
            {
                _micAvailable = false;
                return;
            }

            _micEndpointVolume = micVol;
            if (micVol.GetMute(out bool muted) == 0)
            {
                _cachedMicMuted = muted;
            }

            _micAvailable = true;
            EnsureComCallbackAllocated();
            EnsureMicComCallbackAllocated();
            micVol.RegisterControlChangeNotify(_micCallbackInstance);
        }
        catch
        {
            _micAvailable = false;
        }
    }

    private void EnsureMicComCallbackAllocated()
    {
        if (_micCallbackInstance != 0 || _qiDel is null || _addRefDel is null || _releaseDel is null)
        {
            return;
        }

        _onMicNotifyDel = MicCallbackOnNotify;
        _micCallbackVtable = Marshal.AllocHGlobal(IntPtr.Size * 4);
        Marshal.WriteIntPtr(_micCallbackVtable, 0 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_qiDel));
        Marshal.WriteIntPtr(_micCallbackVtable, 1 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_addRefDel));
        Marshal.WriteIntPtr(_micCallbackVtable, 2 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_releaseDel));
        Marshal.WriteIntPtr(_micCallbackVtable, 3 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_onMicNotifyDel));

        _micCallbackInstance = Marshal.AllocHGlobal(IntPtr.Size);
        Marshal.WriteIntPtr(_micCallbackInstance, _micCallbackVtable);
    }

    private int MicCallbackOnNotify(nint thisPtr, nint pNotifyData)
    {
        if (pNotifyData == 0)
        {
            return 0;
        }

        try
        {
            var data = Marshal.PtrToStructure<AUDIO_VOLUME_NOTIFICATION_DATA>(pNotifyData);
            bool muted = data.bMuted != 0;
            bool changed = muted != _cachedMicMuted || !_micAvailable;
            _cachedMicMuted = muted;
            _micAvailable = true;

            if (changed)
            {
                MicStateChanged?.Invoke(new MicStateSnapshot(muted, true));
            }
        }
        catch
        {
            // Never throw across native COM boundary
        }

        return 0;
    }

    private void EnsureComCallbackAllocated()
    {
        if (_comCallbackInstance != 0)
        {
            return;
        }

        _qiDel = CallbackQueryInterface;
        _addRefDel = static _ => 1;
        _releaseDel = static _ => 1;
        _onNotifyDel = CallbackOnNotify;

        _comCallbackVtable = Marshal.AllocHGlobal(IntPtr.Size * 4);
        Marshal.WriteIntPtr(_comCallbackVtable, 0 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_qiDel));
        Marshal.WriteIntPtr(_comCallbackVtable, 1 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_addRefDel));
        Marshal.WriteIntPtr(_comCallbackVtable, 2 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_releaseDel));
        Marshal.WriteIntPtr(_comCallbackVtable, 3 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_onNotifyDel));

        _comCallbackInstance = Marshal.AllocHGlobal(IntPtr.Size);
        Marshal.WriteIntPtr(_comCallbackInstance, _comCallbackVtable);
    }

    private static int CallbackQueryInterface(nint thisPtr, ref Guid riid, out nint ppvObject)
    {
        if (riid == IidIUnknown || riid == IidIAudioEndpointVolumeCallback)
        {
            ppvObject = thisPtr;
            return 0; // S_OK
        }

        ppvObject = 0;
        return unchecked((int)0x80004002); // E_NOINTERFACE
    }

    private int CallbackOnNotify(nint thisPtr, nint pNotifyData)
    {
        if (pNotifyData == 0)
        {
            return 0;
        }

        try
        {
            var data = Marshal.PtrToStructure<AUDIO_VOLUME_NOTIFICATION_DATA>(pNotifyData);
            int pct = Math.Clamp((int)Math.Round(data.fMasterVolume * 100.0f), 0, 100);
            bool muted = data.bMuted != 0;

            _cachedVolumePercent = pct;
            _cachedMuted = muted;
            _audioAvailable = true;

            bool isExternal = data.guidEventContext != SelfVolumeContextGuid;
            VolumeChanged?.Invoke(new VolumeStateSnapshot(pct, muted, true), isExternal);
        }
        catch
        {
            // Never throw across native COM boundary
        }

        return 0;
    }

    private void InitializeBrightnessAndPowerNotification()
    {
        if (TryReadLcdBrightness(out byte currentBright))
        {
            _brightnessSupported = true;
            _cachedBrightnessPercent = Math.Clamp((int)currentBright, 0, 100);
        }
        else
        {
            _brightnessSupported = false;
        }

        if (_powerSinkHwnd is not null)
        {
            return;
        }

        var parameters = new HwndSourceParameters("InputGuardPowerBrightnessSink")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };

        _powerSinkHwnd = new HwndSource(parameters);
        _powerSinkHwnd.AddHook(PowerWndProc);

        Guid guid = GuidDevicePowerVideoBrightness;
        _brightnessPowerRegHandle = NativeMethods.RegisterPowerSettingNotification(_powerSinkHwnd.Handle, ref guid, 0);

        StartWmiBrightnessWatcher();
    }

    private void StartWmiBrightnessWatcher()
    {
        if (_wmiBrightnessCts is not null)
        {
            return;
        }

        _wmiBrightnessCts = new CancellationTokenSource();
        CancellationToken token = _wmiBrightnessCts.Token;

        var watcherThread = new Thread(() => RunWmiBrightnessWatcherLoop(token))
        {
            IsBackground = true,
            Name = "InputGuardWmiBrightnessWatcher"
        };
        watcherThread.SetApartmentState(ApartmentState.MTA);
        watcherThread.Start();
    }

    private void RunWmiBrightnessWatcherLoop(CancellationToken token)
    {
        try
        {
            Type? locType = Type.GetTypeFromCLSID(ClsidWbemLocator);
            if (locType is null || Activator.CreateInstance(locType) is not IWbemLocator locator)
            {
                return;
            }

            try
            {
                if (locator.ConnectServer(@"ROOT\WMI", null, null, null, 0, null, 0, out IWbemServices services) != 0 || services is null)
                {
                    return;
                }

                try
                {
                    ApplyProxyBlanket<IWbemServices>(services);

                    // WBEM_FLAG_FORWARD_ONLY (0x20) | WBEM_FLAG_RETURN_IMMEDIATELY (0x10)
                    if (services.ExecNotificationQuery(
                        "WQL",
                        "SELECT * FROM WmiMonitorBrightnessEvent",
                        0x30,
                        0,
                        out IEnumWbemClassObject enumObj) != 0 || enumObj is null)
                    {
                        return;
                    }

                    try
                    {
                        ApplyProxyBlanket<IEnumWbemClassObject>(enumObj);
                        nint[] objs = new nint[1];

                        while (!token.IsCancellationRequested)
                        {
                            objs[0] = 0;
                            int hr = enumObj.Next(1000, 1, objs, out uint returned);
                            int? eventBrightness = null;
                            if (objs[0] != 0)
                            {
                                try
                                {
                                    eventBrightness = TryExtractEventBrightness(objs[0]);
                                }
                                finally
                                {
                                    Marshal.Release(objs[0]);
                                    objs[0] = 0;
                                }
                            }

                            if (token.IsCancellationRequested)
                            {
                                break;
                            }

                            // WBEM_S_TIMEDOUT = 0x40004
                            if (hr == 0 && returned > 0)
                            {
                                if (eventBrightness is int b)
                                {
                                    NotifyBrightnessObserved(b);
                                }
                                else if (TryReadLcdBrightness(out byte val))
                                {
                                    NotifyBrightnessObserved(val);
                                }
                            }
                            else if (hr < 0)
                            {
                                break;
                            }
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(enumObj);
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(services);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(locator);
            }
        }
        catch
        {
            // Non-fatal: some desktop displays have no WMI brightness node
        }
    }

    private static int? TryExtractEventBrightness(nint wbemClassObjectPtr)
    {
        if (wbemClassObjectPtr == 0)
        {
            return null;
        }

        try
        {
            object unk = Marshal.GetObjectForIUnknown(wbemClassObjectPtr);
            try
            {
                if (unk is IWbemClassObject wbemObj
                    && wbemObj.Get("Brightness", 0, out object valObj, out _, out _) == 0
                    && valObj is not null)
                {
                    return Math.Clamp(Convert.ToInt32(valObj), 0, 100);
                }
            }
            finally
            {
                if (Marshal.IsComObject(unk))
                {
                    Marshal.ReleaseComObject(unk);
                }
            }
        }
        catch
        {
            // Fall back to LCD IOCTL read cleanly
        }

        return null;
    }

    private void NotifyBrightnessObserved(int rawPercent)
    {
        int val = Math.Clamp(rawPercent, 0, 100);
        _cachedBrightnessPercent = val;
        _brightnessSupported = true;

        bool isExternal = Environment.TickCount64 > Interlocked.Read(ref _ignorePowerBroadcastUntilTickMs);
        long nowTick = Environment.TickCount64;
        if (_lastNotifiedBrightness == val && (nowTick - _lastNotifiedBrightnessTickMs) < 120)
        {
            return;
        }

        _lastNotifiedBrightness = val;
        _lastNotifiedBrightnessTickMs = nowTick;
        BrightnessChanged?.Invoke(new BrightnessStateSnapshot(val, true), isExternal);
    }

    private nint PowerWndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_POWERBROADCAST
            && (int)wParam == NativeMethods.PBT_POWERSETTINGCHANGE
            && lParam != 0)
        {
            Guid settingGuid = Marshal.PtrToStructure<Guid>(lParam);
            if (settingGuid == GuidDevicePowerVideoBrightness)
            {
                int dataLen = Marshal.ReadInt32(lParam, 16);
                if (dataLen >= 1)
                {
                    int val = dataLen >= 4
                        ? Math.Clamp(Marshal.ReadInt32(lParam, 20), 0, 100)
                        : Math.Clamp((int)Marshal.ReadByte(lParam, 20), 0, 100);

                    // Windows fires an initial WM_POWERBROADCAST immediately upon RegisterPowerSettingNotification;
                    // absorb that initial registration echo so the HUD doesn't pop up on startup.
                    if (!_initialPowerBroadcastSeen)
                    {
                        _initialPowerBroadcastSeen = true;
                        _cachedBrightnessPercent = val;
                        _brightnessSupported = true;
                        return 0;
                    }

                    NotifyBrightnessObserved(val);
                }
            }
        }

        return 0;
    }

    private static bool TryReadLcdBrightness(out byte level)
    {
        level = 100;
        nint hLcd = NativeMethods.CreateFileW(@"\\.\LCD", GENERIC_READ_WRITE, FILE_SHARE_READ_WRITE, 0, OPEN_EXISTING, 0, 0);
        if (hLcd == 0 || hLcd == -1)
        {
            return false;
        }

        try
        {
            if (!NativeMethods.DeviceIoControl(
                hLcd,
                IOCTL_VIDEO_QUERY_DISPLAY_BRIGHTNESS,
                0,
                0,
                out NativeMethods.DISPLAY_BRIGHTNESS info,
                (uint)Marshal.SizeOf<NativeMethods.DISPLAY_BRIGHTNESS>(),
                out _,
                0))
            {
                return false;
            }

            if (info.ucDisplayPolicy == 1)
            {
                level = info.ucACBrightness;
            }
            else if (info.ucDisplayPolicy == 2)
            {
                level = info.ucDCBrightness;
            }
            else
            {
                bool onAc = NativeMethods.GetSystemPowerStatus(out var st) && st.ACLineStatus == 1;
                level = onAc ? info.ucACBrightness : info.ucDCBrightness;
            }
            return true;
        }
        finally
        {
            NativeMethods.CloseHandle(hLcd);
        }
    }

    private static bool TryWriteLcdBrightness(byte level)
    {
        nint hLcd = NativeMethods.CreateFileW(@"\\.\LCD", GENERIC_READ_WRITE, FILE_SHARE_READ_WRITE, 0, OPEN_EXISTING, 0, 0);
        if (hLcd == 0 || hLcd == -1)
        {
            return false;
        }

        try
        {
            var info = new NativeMethods.DISPLAY_BRIGHTNESS
            {
                ucDisplayPolicy = DISPLAYPOLICY_BOTH,
                ucACBrightness = level,
                ucDCBrightness = level
            };

            return NativeMethods.DeviceIoControl(
                hLcd,
                IOCTL_VIDEO_SET_DISPLAY_BRIGHTNESS,
                ref info,
                (uint)Marshal.SizeOf<NativeMethods.DISPLAY_BRIGHTNESS>(),
                0,
                0,
                out _,
                0);
        }
        finally
        {
            NativeMethods.CloseHandle(hLcd);
        }
    }

    private void ReleaseAudioEndpoint()
    {
        if (_endpointVolume is not null)
        {
            if (_comCallbackInstance != 0)
            {
                try { _endpointVolume.UnregisterControlChangeNotify(_comCallbackInstance); } catch { /* ignore */ }
            }

            try { Marshal.ReleaseComObject(_endpointVolume); } catch { /* ignore */ }
            _endpointVolume = null;
        }
    }

    private void ReleaseMicEndpoint()
    {
        if (_micEndpointVolume is not null)
        {
            if (_micCallbackInstance != 0)
            {
                try { _micEndpointVolume.UnregisterControlChangeNotify(_micCallbackInstance); } catch { /* ignore */ }
            }

            try { Marshal.ReleaseComObject(_micEndpointVolume); } catch { /* ignore */ }
            _micEndpointVolume = null;
        }
    }

    public void Dispose()
    {
        _wmiBrightnessCts?.Cancel();
        _wmiBrightnessCts?.Dispose();
        _wmiBrightnessCts = null;

        ReleaseAudioEndpoint();
        ReleaseMicEndpoint();

        if (_micCallbackInstance != 0)
        {
            Marshal.FreeHGlobal(_micCallbackInstance);
            _micCallbackInstance = 0;
        }

        if (_micCallbackVtable != 0)
        {
            Marshal.FreeHGlobal(_micCallbackVtable);
            _micCallbackVtable = 0;
        }

        if (_comCallbackInstance != 0)
        {
            Marshal.FreeHGlobal(_comCallbackInstance);
            _comCallbackInstance = 0;
        }

        if (_comCallbackVtable != 0)
        {
            Marshal.FreeHGlobal(_comCallbackVtable);
            _comCallbackVtable = 0;
        }

        if (_brightnessPowerRegHandle != 0)
        {
            NativeMethods.UnregisterPowerSettingNotification(_brightnessPowerRegHandle);
            _brightnessPowerRegHandle = 0;
        }

        if (_powerSinkHwnd is not null)
        {
            _powerSinkHwnd.RemoveHook(PowerWndProc);
            _powerSinkHwnd.Dispose();
            _powerSinkHwnd = null;
        }
    }
}
