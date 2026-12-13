using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace WheelGuard;

internal sealed record ConsumerHidDevice(string DeviceKey, string DisplayName, string InstanceId, bool IsDisabled);

internal static partial class HeadsetHidController
{
    private const uint DIGCF_PRESENT = 0x02;
    private const uint DIGCF_ALLCLASSES = 0x04;
    private const uint DIF_PROPERTYCHANGE = 0x12;
    private const uint DICS_ENABLE = 0x01;
    private const uint DICS_DISABLE = 0x02;
    private const uint DICS_FLAG_GLOBAL = 0x01;
    private const uint DN_HAS_PROBLEM = 0x0400;
    private const uint CM_PROB_DISABLED = 0x16;

    private const uint SPDRP_DEVICEDESC = 0x00;
    private const uint SPDRP_HARDWAREID = 0x01;
    private const uint SPDRP_FRIENDLYNAME = 0x0C;

    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    private static readonly HashSet<string> GenericDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Dispositivo compuesto USB",
        "USB Composite Device",
        "Dispositivo de entrada USB",
        "USB Input Device",
        "Dispositivo de control del consumidor compatible con HID",
        "HID-compliant consumer control device"
    };

    [GeneratedRegex(@"VID_[0-9A-F]{4}&PID_[0-9A-F]{4}", RegexOptions.IgnoreCase)]
    private static partial Regex VidPidRegex();

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_CLASSINSTALL_HEADER
    {
        public uint cbSize;
        public uint InstallFunction;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_PROPCHANGE_PARAMS
    {
        public SP_CLASSINSTALL_HEADER ClassInstallHeader;
        public uint StateChange;
        public uint Scope;
        public uint HwProfile;
    }

    public static List<ConsumerHidDevice> ListConsumerDevices()
    {
        Dictionary<string, string> friendlyNames = BuildFriendlyNameMap();
        var results = new List<ConsumerHidDevice>();

        IntPtr deviceInfoSet = SetupDiGetClassDevs(IntPtr.Zero, "HID", IntPtr.Zero, DIGCF_ALLCLASSES | DIGCF_PRESENT);
        if (deviceInfoSet == IntPtr.Zero || deviceInfoSet == INVALID_HANDLE_VALUE)
        {
            return results;
        }

        try
        {
            var devInfo = new SP_DEVINFO_DATA
            {
                cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>()
            };

            uint index = 0;
            char[] instanceBuffer = new char[512];

            while (SetupDiEnumDeviceInfo(deviceInfoSet, index, ref devInfo))
            {
                index++;

                if (!IsConsumerControlDevice(deviceInfoSet, ref devInfo))
                {
                    continue;
                }

                if (!SetupDiGetDeviceInstanceId(deviceInfoSet, ref devInfo, instanceBuffer, (uint)instanceBuffer.Length, out uint requiredSize))
                {
                    continue;
                }

                int length = (int)Math.Min(requiredSize, (uint)instanceBuffer.Length);
                string instanceId = new string(instanceBuffer, 0, length).TrimEnd('\0');
                string deviceKey = ExtractDeviceKey(instanceId);
                if (string.IsNullOrEmpty(deviceKey))
                {
                    continue;
                }

                string displayName = ResolveDisplayName(instanceId, deviceKey, friendlyNames);
                bool isDisabled = IsDeviceDisabled(devInfo.DevInst);
                results.Add(new ConsumerHidDevice(deviceKey, displayName, instanceId, isDisabled));
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(deviceInfoSet);
        }

        return results
            .OrderBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.DeviceKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static (bool Success, string? Error) SetDeviceBlocked(string deviceKey, bool block)
    {
        if (string.IsNullOrWhiteSpace(deviceKey))
        {
            return (false, "Identificador de dispositivo vacío.");
        }

        IntPtr deviceInfoSet = SetupDiGetClassDevs(IntPtr.Zero, "HID", IntPtr.Zero, DIGCF_ALLCLASSES | DIGCF_PRESENT);
        if (deviceInfoSet == IntPtr.Zero || deviceInfoSet == INVALID_HANDLE_VALUE)
        {
            return (false, new Win32Exception(Marshal.GetLastWin32Error()).Message);
        }

        bool anyMatched = false;
        string? lastError = null;

        try
        {
            var devInfo = new SP_DEVINFO_DATA
            {
                cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>()
            };

            uint index = 0;
            char[] instanceBuffer = new char[512];

            while (SetupDiEnumDeviceInfo(deviceInfoSet, index, ref devInfo))
            {
                index++;

                if (!SetupDiGetDeviceInstanceId(deviceInfoSet, ref devInfo, instanceBuffer, (uint)instanceBuffer.Length, out uint requiredSize))
                {
                    continue;
                }

                int length = (int)Math.Min(requiredSize, (uint)instanceBuffer.Length);
                string instanceId = new string(instanceBuffer, 0, length).TrimEnd('\0');
                string currentKey = ExtractDeviceKey(instanceId);

                if (!string.Equals(currentKey, deviceKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                anyMatched = true;
                bool isDisabled = IsDeviceDisabled(devInfo.DevInst);
                if (isDisabled != block)
                {
                    if (!TrySetDeviceState(deviceInfoSet, ref devInfo, enable: !block, out string? error))
                    {
                        lastError = error;
                    }
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(deviceInfoSet);
        }

        if (lastError is not null)
        {
            return (false, lastError);
        }

        return anyMatched ? (true, null) : (true, null);
    }

    public static (int ActiveBlockedCount, string? LastError) SyncBlockedDevices(IEnumerable<string> blockedDeviceKeys)
    {
        var keySet = new HashSet<string>(
            blockedDeviceKeys.Where(k => !string.IsNullOrWhiteSpace(k)),
            StringComparer.OrdinalIgnoreCase);

        if (keySet.Count == 0)
        {
            return (0, null);
        }

        IntPtr deviceInfoSet = SetupDiGetClassDevs(IntPtr.Zero, "HID", IntPtr.Zero, DIGCF_ALLCLASSES | DIGCF_PRESENT);
        if (deviceInfoSet == IntPtr.Zero || deviceInfoSet == INVALID_HANDLE_VALUE)
        {
            return (0, new Win32Exception(Marshal.GetLastWin32Error()).Message);
        }

        int activeBlockedCount = 0;
        string? lastError = null;

        try
        {
            var devInfo = new SP_DEVINFO_DATA
            {
                cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>()
            };

            uint index = 0;
            char[] instanceBuffer = new char[512];

            while (SetupDiEnumDeviceInfo(deviceInfoSet, index, ref devInfo))
            {
                index++;

                if (!SetupDiGetDeviceInstanceId(deviceInfoSet, ref devInfo, instanceBuffer, (uint)instanceBuffer.Length, out uint requiredSize))
                {
                    continue;
                }

                int length = (int)Math.Min(requiredSize, (uint)instanceBuffer.Length);
                string instanceId = new string(instanceBuffer, 0, length).TrimEnd('\0');
                string currentKey = ExtractDeviceKey(instanceId);

                if (!keySet.Contains(currentKey))
                {
                    continue;
                }

                bool isDisabled = IsDeviceDisabled(devInfo.DevInst);
                if (!isDisabled)
                {
                    if (TrySetDeviceState(deviceInfoSet, ref devInfo, enable: false, out string? error))
                    {
                        isDisabled = IsDeviceDisabled(devInfo.DevInst);
                    }
                    else
                    {
                        lastError = error;
                    }
                }

                if (isDisabled)
                {
                    activeBlockedCount++;
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(deviceInfoSet);
        }

        return (activeBlockedCount, lastError);
    }

    private static Dictionary<string, string> BuildFriendlyNameMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Prefer USB names first, then MEDIA names overwrite with friendlier product names (e.g. "Logitech G733 Gaming Headset").
        CollectFriendlyNamesForEnumerator("USB", map, overwriteExisting: false);
        CollectFriendlyNamesForEnumerator("MEDIA", map, overwriteExisting: true);
        return map;
    }

    private static void CollectFriendlyNamesForEnumerator(string enumerator, Dictionary<string, string> map, bool overwriteExisting)
    {
        IntPtr deviceInfoSet = SetupDiGetClassDevs(IntPtr.Zero, enumerator, IntPtr.Zero, DIGCF_ALLCLASSES | DIGCF_PRESENT);
        if (deviceInfoSet == IntPtr.Zero || deviceInfoSet == INVALID_HANDLE_VALUE)
        {
            return;
        }

        try
        {
            var devInfo = new SP_DEVINFO_DATA
            {
                cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>()
            };

            uint index = 0;
            char[] instanceBuffer = new char[512];

            while (SetupDiEnumDeviceInfo(deviceInfoSet, index, ref devInfo))
            {
                index++;

                if (!SetupDiGetDeviceInstanceId(deviceInfoSet, ref devInfo, instanceBuffer, (uint)instanceBuffer.Length, out uint requiredSize))
                {
                    continue;
                }

                int length = (int)Math.Min(requiredSize, (uint)instanceBuffer.Length);
                string instanceId = new string(instanceBuffer, 0, length).TrimEnd('\0');

                Match match = VidPidRegex().Match(instanceId);
                if (!match.Success)
                {
                    continue;
                }

                string vidPid = match.Value.ToUpperInvariant();
                string? name = GetRegistryStringProperty(deviceInfoSet, ref devInfo, SPDRP_FRIENDLYNAME)
                    ?? GetRegistryStringProperty(deviceInfoSet, ref devInfo, SPDRP_DEVICEDESC);

                if (string.IsNullOrWhiteSpace(name) || GenericDeviceNames.Contains(name.Trim()))
                {
                    continue;
                }

                if (overwriteExisting || !map.ContainsKey(vidPid))
                {
                    map[vidPid] = name.Trim();
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(deviceInfoSet);
        }
    }

    private static string ResolveDisplayName(string instanceId, string deviceKey, Dictionary<string, string> friendlyNames)
    {
        Match match = VidPidRegex().Match(instanceId);
        if (match.Success)
        {
            string vidPid = match.Value.ToUpperInvariant();
            if (friendlyNames.TryGetValue(vidPid, out string? productName))
            {
                return $"{productName} ({vidPid})";
            }

            return $"Dispositivo HID ({vidPid})";
        }

        return $"Dispositivo HID ({deviceKey})";
    }

    private static string ExtractDeviceKey(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return string.Empty;
        }

        int start = instanceId.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase) ? 4 : 0;
        int lastSlash = instanceId.LastIndexOf('\\');
        if (lastSlash > start)
        {
            return instanceId[start..lastSlash].ToUpperInvariant();
        }

        return instanceId[start..].ToUpperInvariant();
    }

    private static bool IsConsumerControlDevice(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA devInfo)
    {
        string[] hardwareIds = GetRegistryMultiStringProperty(deviceInfoSet, ref devInfo, SPDRP_HARDWAREID);
        foreach (string id in hardwareIds)
        {
            if (id.Contains("HID_DEVICE_SYSTEM_CONSUMER", StringComparison.OrdinalIgnoreCase) ||
                id.Contains("UP:000C_U:0001", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? GetRegistryStringProperty(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA devInfo, uint property)
    {
        byte[] buffer = new byte[1024];
        if (!SetupDiGetDeviceRegistryProperty(deviceInfoSet, ref devInfo, property, out _, buffer, (uint)buffer.Length, out uint requiredSize))
        {
            return null;
        }

        int byteCount = (int)Math.Min(requiredSize, (uint)buffer.Length);
        if (byteCount <= 0)
        {
            return null;
        }

        return Encoding.Unicode.GetString(buffer, 0, byteCount).TrimEnd('\0');
    }

    private static string[] GetRegistryMultiStringProperty(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA devInfo, uint property)
    {
        byte[] buffer = new byte[4096];
        if (!SetupDiGetDeviceRegistryProperty(deviceInfoSet, ref devInfo, property, out _, buffer, (uint)buffer.Length, out uint requiredSize))
        {
            return Array.Empty<string>();
        }

        int byteCount = (int)Math.Min(requiredSize, (uint)buffer.Length);
        if (byteCount <= 0)
        {
            return Array.Empty<string>();
        }

        string raw = Encoding.Unicode.GetString(buffer, 0, byteCount);
        return raw.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    private static bool IsDeviceDisabled(uint devInst)
    {
        uint cr = CM_Get_DevNode_Status(out uint status, out uint problemNumber, devInst, 0);
        if (cr != 0)
        {
            return false;
        }

        return (status & DN_HAS_PROBLEM) != 0 && problemNumber == CM_PROB_DISABLED;
    }

    private static bool TrySetDeviceState(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA devInfo, bool enable, out string? error)
    {
        var propChangeParams = new SP_PROPCHANGE_PARAMS
        {
            ClassInstallHeader = new SP_CLASSINSTALL_HEADER
            {
                cbSize = (uint)Marshal.SizeOf<SP_CLASSINSTALL_HEADER>(),
                InstallFunction = DIF_PROPERTYCHANGE
            },
            StateChange = enable ? DICS_ENABLE : DICS_DISABLE,
            Scope = DICS_FLAG_GLOBAL,
            HwProfile = 0
        };

        if (!SetupDiSetClassInstallParams(deviceInfoSet, ref devInfo, ref propChangeParams, (uint)Marshal.SizeOf<SP_PROPCHANGE_PARAMS>()))
        {
            error = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }

        if (!SetupDiCallClassInstaller(DIF_PROPERTYCHANGE, deviceInfoSet, ref devInfo))
        {
            error = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }

        error = null;
        return true;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(
        IntPtr ClassGuid,
        string? Enumerator,
        IntPtr hwndParent,
        uint Flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr DeviceInfoSet,
        uint MemberIndex,
        ref SP_DEVINFO_DATA DeviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInstanceId(
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData,
        [Out] char[] DeviceInstanceId,
        uint DeviceInstanceIdSize,
        out uint RequiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceRegistryProperty(
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData,
        uint Property,
        out uint PropertyRegDataType,
        [Out] byte[] PropertyBuffer,
        uint PropertyBufferSize,
        out uint RequiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiSetClassInstallParams(
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData,
        ref SP_PROPCHANGE_PARAMS ClassInstallParams,
        uint ClassInstallParamsSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiCallClassInstaller(
        uint InstallFunction,
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_DevNode_Status(
        out uint pulStatus,
        out uint pulProblemNumber,
        uint dnDevInst,
        uint ulFlags);
}
