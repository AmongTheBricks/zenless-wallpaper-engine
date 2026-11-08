using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace ZenlessWallpaper.Services;

/// <summary>
/// One-shot NVIDIA DRS helper. It adds (or updates) an application profile for
/// the current executable and disables the "Press Alt+Z" overlay hint by setting
/// 0x809D5F60 = 0x10000000.
///
/// Writing DRS settings requires administrator rights, so this is only ever
/// invoked from the elevated <c>--fix-nvidia-overlay</c> helper mode; the GUI
/// itself never elevates. Every NVAPI call is optional-with-fallback: Register
/// never throws and always returns a user-readable result.
/// </summary>
internal static class NvidiaProfileService
{
    private const int NvApiOk = 0;

    private const uint OverlaySettingId = 0x809D5F60;
    private const uint OverlayDisabledValue = 0x10000000;

    private const string ProfileName = "Zenless Wallpaper";
    private const string FriendlyName = "Zenless Wallpaper";

    private const uint NvApiInitializeId = 0x0150E828;
    private const uint NvApiUnloadId = 0xD22BDD7E;
    private const uint NvApiDrsCreateSessionId = 0x0694D52E;
    private const uint NvApiDrsDestroySessionId = 0xDAD9CFF8;
    private const uint NvApiDrsLoadSettingsId = 0x375DBD6B;
    private const uint NvApiDrsSaveSettingsId = 0xFCBC7E14;
    private const uint NvApiDrsCreateProfileId = 0xCC176068;
    private const uint NvApiDrsFindProfileByNameId = 0x7E4A9A0B;
    private const uint NvApiDrsCreateApplicationId = 0x4347A9DE;
    private const uint NvApiDrsFindApplicationByNameId = 0xEEE566B2;
    private const uint NvApiDrsSetSettingId = 0x577DD202;
    private const uint NvApiGetErrorMessageId = 0x6C2D048C;

    // NVDRS_SETTING_TYPE / NVDRS_SETTING_LOCATION values used by the overlay hint.
    private const uint SettingTypeInteger = 0;
    private const uint SettingLocationCurrentProfile = 0;

    internal readonly record struct NvidiaProfileResult(bool Success, string Message);

    /// <summary>
    /// Writes the NVIDIA overlay-exclusion setting for the running executable.
    /// Never throws.
    /// </summary>
    internal static NvidiaProfileResult Register()
    {
        IntPtr library = IntPtr.Zero;
        IntPtr session = IntPtr.Zero;
        NvDestroySession? destroySession = null;
        NvUnload? unload = null;
        NvGetErrorMessage? getErrorMessage = null;
        var initialized = false;

        try
        {
            var libraryName = Environment.Is64BitProcess ? "nvapi64.dll" : "nvapi.dll";
            if (!NativeLibrary.TryLoad(libraryName, out library))
            {
                var missing =
                    $"NVIDIA driver library ({libraryName}) was not found, so there is no NVIDIA overlay profile to update.";
                LogService.Info($"NVIDIA profile helper: {missing}");
                return new NvidiaProfileResult(false, missing);
            }

            LogService.Info($"NVIDIA profile helper: loaded {libraryName}.");

            if (!NativeLibrary.TryGetExport(library, "nvapi_QueryInterface", out var queryAddress)
                || queryAddress == IntPtr.Zero)
            {
                var noExport =
                    $"{libraryName} is not a usable NVIDIA API ({libraryName} has no nvapi_QueryInterface export).";
                LogService.Error($"NVIDIA profile helper: {noExport}");
                return new NvidiaProfileResult(false, noExport);
            }

            var query = Marshal.GetDelegateForFunctionPointer<NvQueryInterface>(queryAddress);

            LogService.Info(
                "NVIDIA profile helper struct sizes: " +
                $"profile={Marshal.SizeOf<DRSProfileV1>()}, " +
                $"application={Marshal.SizeOf<DRSApplicationV1>()}, " +
                $"setting={Marshal.SizeOf<DRSSettingV1>()}, " +
                $"value={Marshal.SizeOf<DRSValue>()} " +
                "(expected 4116, 12296, 12320, 4100).");

            var initialize = Marshal.GetDelegateForFunctionPointer<NvInitialize>(
                Resolve(query, NvApiInitializeId));
            unload = Marshal.GetDelegateForFunctionPointer<NvUnload>(
                Resolve(query, NvApiUnloadId));
            var createSession = Marshal.GetDelegateForFunctionPointer<NvCreateSession>(
                Resolve(query, NvApiDrsCreateSessionId));
            destroySession = Marshal.GetDelegateForFunctionPointer<NvDestroySession>(
                Resolve(query, NvApiDrsDestroySessionId));
            var loadSettings = Marshal.GetDelegateForFunctionPointer<NvSessionCall>(
                Resolve(query, NvApiDrsLoadSettingsId));
            var saveSettings = Marshal.GetDelegateForFunctionPointer<NvSessionCall>(
                Resolve(query, NvApiDrsSaveSettingsId));
            var createProfile = Marshal.GetDelegateForFunctionPointer<NvCreateProfile>(
                Resolve(query, NvApiDrsCreateProfileId));
            var findProfileByName = Marshal.GetDelegateForFunctionPointer<NvFindProfileByName>(
                Resolve(query, NvApiDrsFindProfileByNameId));
            var createApplication = Marshal.GetDelegateForFunctionPointer<NvCreateApplication>(
                Resolve(query, NvApiDrsCreateApplicationId));
            var findApplicationByName = Marshal.GetDelegateForFunctionPointer<NvFindApplicationByName>(
                Resolve(query, NvApiDrsFindApplicationByNameId));
            var setSetting = Marshal.GetDelegateForFunctionPointer<NvSetSetting>(
                Resolve(query, NvApiDrsSetSettingId));

            getErrorMessage = TryResolve<NvGetErrorMessage>(query, NvApiGetErrorMessageId);

            var status = initialize();
            if (status != NvApiOk)
            {
                var message = $"NVIDIA API initialization failed ({StatusText(status, getErrorMessage)}).";
                LogService.Error($"NVIDIA profile helper: {message}");
                return new NvidiaProfileResult(false, message);
            }

            initialized = true;
            LogService.Info("NVIDIA profile helper: NvAPI_Initialize succeeded.");

            status = createSession(out session);
            if (status != NvApiOk)
            {
                var message = $"NVIDIA profile session creation failed ({StatusText(status, getErrorMessage)}).";
                LogService.Error($"NVIDIA profile helper: {message}");
                return new NvidiaProfileResult(false, message);
            }

            LogService.Info($"NVIDIA profile helper: created DRS session 0x{session:X}.");

            status = loadSettings(session);
            if (status != NvApiOk)
            {
                var message = $"NVIDIA profile load failed ({StatusText(status, getErrorMessage)}).";
                LogService.Error($"NVIDIA profile helper: {message}");
                return new NvidiaProfileResult(false, message);
            }

            LogService.Info("NVIDIA profile helper: NvAPI_DRS_LoadSettings succeeded.");

            var profileName = new NvUnicodeString(ProfileName);
            status = findProfileByName(session, ref profileName, out var profileHandle);

            if (status != NvApiOk)
            {
                LogService.Info(
                    $"NVIDIA profile helper: profile '{ProfileName}' not found " +
                    $"({StatusText(status, getErrorMessage)}); creating it.");

                var profile = new DRSProfileV1
                {
                    version = VersionOf<DRSProfileV1>(),
                    profileName = new NvUnicodeString(ProfileName),
                    gpuSupport = 0x7,
                    isPredefined = 0,
                    numberOfApplications = 0,
                    numberOfSettings = 0,
                };

                status = createProfile(session, ref profile, out profileHandle);
                if (status != NvApiOk)
                {
                    var message = $"NVIDIA profile creation failed ({StatusText(status, getErrorMessage)}).";
                    LogService.Error($"NVIDIA profile helper: {message}");
                    return new NvidiaProfileResult(false, message);
                }

                LogService.Info(
                    $"NVIDIA profile helper: created profile '{ProfileName}' (handle 0x{profileHandle:X}).");
            }
            else
            {
                LogService.Info(
                    $"NVIDIA profile helper: found profile '{ProfileName}' (handle 0x{profileHandle:X}).");
            }

            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                exePath = Process.GetCurrentProcess().MainModule?.FileName;
            }

            if (string.IsNullOrWhiteSpace(exePath))
            {
                const string message =
                    "The current executable path could not be determined, so no NVIDIA profile was written.";
                LogService.Error($"NVIDIA profile helper: {message}");
                return new NvidiaProfileResult(false, message);
            }

            LogService.Info($"NVIDIA profile helper: application path is {exePath}.");

            var applicationName = new NvUnicodeString(exePath);
            var application = new DRSApplicationV1
            {
                // NvAPI_DRS_FindApplicationByName is [In, Out]; the version must
                // be present before the call.
                version = VersionOf<DRSApplicationV1>(),
            };

            status = findApplicationByName(
                session,
                ref applicationName,
                out var applicationProfileHandle,
                ref application);

            if (status == NvApiOk)
            {
                profileHandle = applicationProfileHandle;
                LogService.Info(
                    $"NVIDIA profile helper: application is already registered " +
                    $"(profile handle 0x{profileHandle:X}).");
            }
            else
            {
                LogService.Info(
                    $"NVIDIA profile helper: application is not registered " +
                    $"({StatusText(status, getErrorMessage)}); creating the entry.");

                var newApplication = new DRSApplicationV1
                {
                    version = VersionOf<DRSApplicationV1>(),
                    isPredefined = 0,
                    applicationName = new NvUnicodeString(exePath),
                    friendlyName = new NvUnicodeString(FriendlyName),
                    launcherName = new NvUnicodeString(string.Empty),
                };

                status = createApplication(session, profileHandle, ref newApplication);
                if (status != NvApiOk)
                {
                    var message =
                        $"NVIDIA application registration failed ({StatusText(status, getErrorMessage)}).";
                    LogService.Error($"NVIDIA profile helper: {message}");
                    return new NvidiaProfileResult(false, message);
                }

                LogService.Info($"NVIDIA profile helper: registered {exePath}.");
            }

            var setting = new DRSSettingV1
            {
                version = VersionOf<DRSSettingV1>(),
                settingName = new NvUnicodeString(string.Empty),
                settingId = OverlaySettingId,
                settingType = SettingTypeInteger,
                settingLocation = SettingLocationCurrentProfile,
                isCurrentPredefined = 0,
                isPredefinedValid = 0,
                predefinedValue = new DRSValue(0),
                currentValue = new DRSValue(OverlayDisabledValue),
            };

            status = setSetting(session, profileHandle, ref setting);
            if (status != NvApiOk)
            {
                var message =
                    $"NVIDIA setting 0x{OverlaySettingId:X8} could not be set " +
                    $"({StatusText(status, getErrorMessage)}).";
                LogService.Error($"NVIDIA profile helper: {message}");
                return new NvidiaProfileResult(false, message);
            }

            LogService.Info(
                $"NVIDIA profile helper: set 0x{OverlaySettingId:X8} = 0x{OverlayDisabledValue:X8}.");

            status = saveSettings(session);
            if (status != NvApiOk)
            {
                var message =
                    $"NVIDIA profile save failed (status 0x{status:X8}). " +
                    "Run this action as administrator.";
                LogService.Error(
                    $"NVIDIA profile helper: {message} {StatusText(status, getErrorMessage)}");
                return new NvidiaProfileResult(false, message);
            }

            LogService.Info("NVIDIA profile helper: NvAPI_DRS_SaveSettings succeeded.");

            return new NvidiaProfileResult(
                true,
                "NVIDIA overlay exclusion applied for ZenlessWallpaper.exe. " +
                "Restart the app (or the NVIDIA overlay) for it to take effect.");
        }
        catch (Exception exception)
        {
            LogService.Exception("NVIDIA profile helper failed", exception);
            return new NvidiaProfileResult(
                false,
                $"NVIDIA profile helper failed: {exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            if (destroySession is not null && session != IntPtr.Zero)
            {
                try
                {
                    var status = destroySession(session);
                    if (status != NvApiOk)
                    {
                        LogService.Error(
                            $"NVIDIA profile helper: NvAPI_DRS_DestroySession returned 0x{status:X8}.");
                    }
                }
                catch (Exception exception)
                {
                    LogService.Exception("NVIDIA profile session dispose failed", exception);
                }
            }

            if (unload is not null && initialized)
            {
                try
                {
                    var status = unload();
                    if (status != NvApiOk)
                    {
                        LogService.Error($"NVIDIA profile helper: NvAPI_Unload returned 0x{status:X8}.");
                    }
                }
                catch (Exception exception)
                {
                    LogService.Exception("NVIDIA profile unload failed", exception);
                }
            }

            if (library != IntPtr.Zero)
            {
                try
                {
                    NativeLibrary.Free(library);
                }
                catch (Exception exception)
                {
                    LogService.Exception("NVIDIA library free failed", exception);
                }
            }
        }
    }

    private static IntPtr Resolve(NvQueryInterface query, uint functionId)
    {
        var address = query(functionId);
        if (address == IntPtr.Zero)
        {
            throw new EntryPointNotFoundException(
                $"NVIDIA API function 0x{functionId:X8} is not available.");
        }

        return address;
    }

    private static T? TryResolve<T>(NvQueryInterface query, uint functionId)
        where T : Delegate
    {
        try
        {
            var address = query(functionId);
            return address == IntPtr.Zero
                ? null
                : Marshal.GetDelegateForFunctionPointer<T>(address);
        }
        catch
        {
            return null;
        }
    }

    private static string StatusText(int status, NvGetErrorMessage? getErrorMessage)
    {
        if (status == NvApiOk)
        {
            return "NVAPI_OK";
        }

        var description = string.Empty;
        if (getErrorMessage is not null)
        {
            try
            {
                var buffer = new StringBuilder(64);
                if (getErrorMessage(status, buffer) == NvApiOk)
                {
                    description = buffer.ToString();
                }
            }
            catch
            {
                // Error descriptions are best-effort.
            }
        }

        return string.IsNullOrWhiteSpace(description)
            ? $"0x{status:X8}"
            : $"0x{status:X8} {description}";
    }

    private static uint VersionOf<T>()
        where T : struct
    {
        return (uint)Marshal.SizeOf<T>() | (1u << 16);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr NvQueryInterface(uint functionId);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvInitialize();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvUnload();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvCreateSession(out IntPtr session);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvDestroySession(IntPtr session);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvSessionCall(IntPtr session);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvFindProfileByName(
        IntPtr session,
        ref NvUnicodeString name,
        out IntPtr profile);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvCreateProfile(
        IntPtr session,
        ref DRSProfileV1 profile,
        out IntPtr profileHandle);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvFindApplicationByName(
        IntPtr session,
        ref NvUnicodeString applicationName,
        out IntPtr profileHandle,
        [In, Out] ref DRSApplicationV1 application);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvCreateApplication(
        IntPtr session,
        IntPtr profileHandle,
        ref DRSApplicationV1 application);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvSetSetting(
        IntPtr session,
        IntPtr profileHandle,
        ref DRSSettingV1 setting);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private delegate int NvGetErrorMessage(int status, StringBuilder description);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 8)]
    private struct NvUnicodeString
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 2048)]
        public string Value;

        public NvUnicodeString(string value)
        {
            Value = value;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 8)]
    private struct DRSValue
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4100)]
        public byte[] Data;

        public DRSValue(uint value)
        {
            Data = new byte[4100];
            Data[0] = (byte)(value & 0xFF);
            Data[1] = (byte)((value >> 8) & 0xFF);
            Data[2] = (byte)((value >> 16) & 0xFF);
            Data[3] = (byte)((value >> 24) & 0xFF);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 8)]
    private struct DRSProfileV1
    {
        public uint version;
        public NvUnicodeString profileName;
        public uint gpuSupport;
        public uint isPredefined;
        public uint numberOfApplications;
        public uint numberOfSettings;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 8)]
    private struct DRSApplicationV1
    {
        public uint version;
        public uint isPredefined;
        public NvUnicodeString applicationName;
        public NvUnicodeString friendlyName;
        public NvUnicodeString launcherName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 8)]
    private struct DRSSettingV1
    {
        public uint version;
        public NvUnicodeString settingName;
        public uint settingId;
        public uint settingType;
        public uint settingLocation;
        public uint isCurrentPredefined;
        public uint isPredefinedValid;
        public DRSValue predefinedValue;
        public DRSValue currentValue;
    }
}
