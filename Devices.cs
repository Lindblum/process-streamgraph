using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ProcessStreamgraph
{
    internal enum DeviceState { Working, Problem, Disabled, Disconnected }

    /// <summary>One device as Device Manager knows it, read through SetupAPI.</summary>
    internal sealed class DeviceInfo
    {
        public string InstanceId = "";
        public string Name = "";
        public string ClassName = "";       // the type, as Device Manager words it ("Bluetooth", "Disk drives")
        public Guid ClassGuid;
        public string Manufacturer = "";
        public DeviceState State;
        public int ProblemCode;
        public bool Present;
        public bool Hidden;                 // not shown by Device Manager unless it shows hidden devices
        public DateTime? Connected;         // last arrival: plugged in, or found at startup
        public DateTime? Disconnected;      // last removal
        public DateTime? Installed;         // first installed on this computer
        public string DriverProvider = "", DriverVersion = "", Service = "", Location = "", ParentId = "", Enumerator = "";
        public string BiosName = "";        // the firmware's (ACPI) name, such as \_SB.PCI0.XHC
        public string PdoName = "";         // the kernel's device object, such as \Device\00000042
        public string Drives = "";          // drive letters of a disk, volume or USB storage device, such as "E:"
        public string Resolution = "";      // a monitor's display mode, or a display adapter's monitors' modes
        public string Model = "";           // the product, when its vendor and product IDs are known ones
        public string BluetoothAddress = "";// its own, or that of the Bluetooth link it is on, such as 75:01:E1:A8:94:F6
        public DateTime? DriverDate;
        public string[] HardwareIds = Array.Empty<string>();
        public TreeNode Node;

        public string StatusText
        {
            get
            {
                switch (State)
                {
                    case DeviceState.Working: return "Working";
                    case DeviceState.Disconnected: return "Not connected";
                    case DeviceState.Disabled: return "Disabled";
                    default: return Devices.ProblemText(ProblemCode);
                }
            }
        }
    }

    /// <summary>Reads the computer's devices, as Device Manager lists them.</summary>
    internal static class Devices
    {
        /// <summary>
        /// Every device Windows knows: those connected now, and with <paramref name="includeAbsent"/> also those
        /// connected before and not now. Safe to call off the UI thread.
        /// </summary>
        public static List<DeviceInfo> Enumerate(bool includeAbsent)
        {
            var result = new List<DeviceInfo>();
            var classNames = new Dictionary<Guid, string>();
            var noDisplay = new Dictionary<Guid, bool>();
            int flags = DIGCF_ALLCLASSES | (includeAbsent ? 0 : DIGCF_PRESENT);
            IntPtr set = SetupDiGetClassDevsW(IntPtr.Zero, null, IntPtr.Zero, flags);
            if (set == INVALID_HANDLE_VALUE) return result;
            try
            {
                var data = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                var buffer = new byte[2048];
                var id = new StringBuilder(512);
                for (int i = 0; SetupDiEnumDeviceInfo(set, i, ref data); i++)
                {
                    var d = new DeviceInfo();
                    if (SetupDiGetDeviceInstanceIdW(set, ref data, id, id.Capacity, out _)) d.InstanceId = id.ToString();

                    string Text(DEVPROPKEY key) => ReadString(set, ref data, key, ref buffer) ?? "";
                    DateTime? Date(DEVPROPKEY key) => ReadDate(set, ref data, key, ref buffer);

                    d.Name = Text(FriendlyName);
                    if (d.Name.Length == 0) d.Name = Text(DeviceDesc);
                    if (d.Name.Length == 0) d.Name = d.InstanceId;
                    d.ClassGuid = data.ClassGuid;
                    d.ClassName = ClassDescription(d.ClassGuid, classNames);
                    if (d.ClassName.Length == 0) d.ClassName = Text(ClassKey);
                    if (d.ClassName.Length == 0) d.ClassName = "Other devices";
                    d.Manufacturer = Text(Manufacturer);
                    d.DriverProvider = Text(DriverProvider);
                    d.DriverVersion = Text(DriverVersion);
                    d.DriverDate = Date(DriverDate);
                    d.Service = Text(Service);
                    d.Location = Text(LocationInfo);
                    d.ParentId = Text(Parent);
                    d.Enumerator = Text(EnumeratorName);
                    d.BiosName = Text(BiosDeviceName);
                    d.PdoName = Text(PdoNameKey);
                    d.HardwareIds = ReadStrings(set, ref data, HardwareIdsKey, ref buffer) ?? Array.Empty<string>();
                    d.Connected = Date(LastArrivalDate);
                    d.Disconnected = Date(LastRemovalDate);
                    d.Installed = Date(FirstInstallDate) ?? Date(InstallDate);

                    bool? present = ReadBool(set, ref data, IsPresent, ref buffer);
                    d.Present = present ?? true;
                    uint status = ReadUInt(set, ref data, DevNodeStatus, ref buffer) ?? 0;
                    d.ProblemCode = (int)(ReadUInt(set, ref data, ProblemCodeKey, ref buffer) ?? 0);
                    if (!d.Present || d.ProblemCode == CM_PROB_PHANTOM) d.State = DeviceState.Disconnected;
                    else if (d.ProblemCode == CM_PROB_DISABLED || d.ProblemCode == CM_PROB_HARDWARE_DISABLED) d.State = DeviceState.Disabled;
                    else if ((status & DN_HAS_PROBLEM) != 0 && d.ProblemCode != 0) d.State = DeviceState.Problem;
                    else d.State = DeviceState.Working;

                    // As Device Manager decides what "Show hidden devices" adds: absent devices, devices that
                    // ask not to be shown, and classes marked as not for display.
                    d.Hidden = !d.Present || (status & DN_NO_SHOW_IN_DM) != 0 || IsNoDisplayClass(d.ClassGuid, noDisplay);
                    result.Add(d);
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
            }
            DeviceModels.Add(result);
            try { AddDriveLetters(result); }
            catch (Exception) { }   // the drive letters are a convenience; the list stands without them
            // Per-monitor DPI awareness for the lookup, so that Windows gives real sizes and scales
            // whatever the calling thread's own awareness is.
            IntPtr awareness = IntPtr.Zero;
            try { awareness = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); }
            catch (EntryPointNotFoundException) { }
            try { AddResolutions(result); }
            catch (Exception) { }
            finally { if (awareness != IntPtr.Zero) SetThreadDpiAwarenessContext(awareness); }
            return result;
        }

        // ---- Display resolutions ----

        /// <summary>
        /// Gives each monitor that is showing part of the desktop its current resolution, refresh rate and
        /// scale, and each display adapter those of the monitors it drives.
        /// </summary>
        private static void AddResolutions(List<DeviceInfo> devices)
        {
            var byId = new Dictionary<string, DeviceInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (DeviceInfo d in devices) byId[d.InstanceId] = d;

            var adapter = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            for (int a = 0; EnumDisplayDevicesW(null, a, ref adapter, 0); a++, adapter.cb = Marshal.SizeOf<DISPLAY_DEVICE>())
            {
                if ((adapter.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) == 0) continue;
                var mode = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
                if (!EnumDisplaySettingsW(adapter.DeviceName, ENUM_CURRENT_SETTINGS, ref mode)) continue;
                string text = $"{mode.dmPelsWidth} \u00d7 {mode.dmPelsHeight}";
                if (mode.dmDisplayFrequency > 1) text += $", {mode.dmDisplayFrequency} Hz";
                IntPtr monitor = MonitorFromPoint(new POINT { X = mode.dmPositionX, Y = mode.dmPositionY }, MONITOR_DEFAULTTONULL);
                if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0)
                    text += $", {dpi * 100 / 96}%";

                // The monitors on this output, by their device interface paths, which hold their instance IDs:
                // \\?\DISPLAY#GSM5B7F#5&1f1b6a&0&UID4352#{guid} is DISPLAY\GSM5B7F\5&1f1b6a&0&UID4352.
                var screen = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
                for (int m = 0; EnumDisplayDevicesW(adapter.DeviceName, m, ref screen, EDD_GET_DEVICE_INTERFACE_NAME); m++, screen.cb = Marshal.SizeOf<DISPLAY_DEVICE>())
                {
                    if ((screen.StateFlags & DISPLAY_DEVICE_ACTIVE) == 0) continue;
                    string path = screen.DeviceID ?? "";
                    if (path.StartsWith(@"\\?\")) path = path.Substring(4);
                    int guid = path.LastIndexOf('#');
                    if (guid > 0) path = path.Substring(0, guid);
                    if (byId.TryGetValue(path.Replace('#', '\\'), out DeviceInfo d)) Append(d, text);
                }

                // The adapter itself, by the hardware ID Windows gives for it.
                foreach (DeviceInfo d in devices)
                    if (d.Present && d.HardwareIds.Any(id => id.Equals(adapter.DeviceID, StringComparison.OrdinalIgnoreCase)))
                        Append(d, text);
            }

            void Append(DeviceInfo d, string text)
            {
                if (d.Resolution.Split(';').Any(part => part.Trim() == text)) return;
                d.Resolution = d.Resolution.Length == 0 ? text : d.Resolution + "; " + text;
            }
        }

        // ---- Drive letters ----

        private static readonly Guid DiskInterface = new Guid("53f56307-b6bf-11d0-94f2-00a0c91efb8b");
        private static readonly Guid CdRomInterface = new Guid("53f56308-b6bf-11d0-94f2-00a0c91efb8b");
        private static readonly Guid VolumeInterface = new Guid("53f5630d-b6bf-11d0-94f2-00a0c91efb8b");

        /// <summary>
        /// Gives each disk, CD or DVD drive and volume the letters of the drives on it, and a USB storage
        /// device the letters of its disk. Disks are matched to letters by their storage device number, and
        /// volumes by their volume name; neither needs administrator rights.
        /// </summary>
        private static void AddDriveLetters(List<DeviceInfo> devices)
        {
            // Each drive letter's storage device number: which disk or optical drive it is on.
            var lettersByNumber = new Dictionary<long, List<string>>();
            foreach (string root in Environment.GetLogicalDrives())
            {
                string letter = root.Substring(0, 2);
                long? number = StorageNumber(@"\\.\" + letter);
                if (number == null) continue;
                if (!lettersByNumber.TryGetValue(number.Value, out List<string> list)) lettersByNumber[number.Value] = list = new List<string>();
                list.Add(letter);
            }

            var byId = new Dictionary<string, DeviceInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (DeviceInfo d in devices) byId[d.InstanceId] = d;

            foreach (Guid kind in new[] { DiskInterface, CdRomInterface })
            {
                foreach (KeyValuePair<string, string> device in Interfaces(kind))
                {
                    if (!byId.TryGetValue(device.Key, out DeviceInfo d)) continue;
                    long? number = StorageNumber(device.Value);
                    if (number == null || !lettersByNumber.TryGetValue(number.Value, out List<string> letters)) continue;
                    d.Drives = string.Join(", ", letters);
                    // A USB disk's own device sits under the USB device it is part of ("USB Mass Storage
                    // Device"), which is the one plugged in, so it gets the letters too.
                    if (byId.TryGetValue(d.ParentId, out DeviceInfo parent) && IsUsbStorage(parent))
                        parent.Drives = parent.Drives.Length == 0 ? d.Drives : parent.Drives + ", " + d.Drives;
                }
            }

            foreach (KeyValuePair<string, string> volume in Interfaces(VolumeInterface))
            {
                if (!byId.TryGetValue(volume.Key, out DeviceInfo d)) continue;
                var name = new StringBuilder(64);
                if (!GetVolumeNameForVolumeMountPointW(volume.Value + "\\", name, name.Capacity)) continue;
                var paths = new char[1024];
                if (!GetVolumePathNamesForVolumeNameW(name.ToString(), paths, paths.Length, out _)) continue;
                var letters = new string(paths).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries)
                    .Where(path => path.Length == 3 && path[1] == ':').Select(path => path.Substring(0, 2));
                d.Drives = string.Join(", ", letters);
            }
        }

        private static bool IsUsbStorage(DeviceInfo d) =>
            d.Service.Equals("USBSTOR", StringComparison.OrdinalIgnoreCase) || d.Service.Equals("UASPStor", StringComparison.OrdinalIgnoreCase);

        /// <summary>The present devices with an interface of a kind: each device's instance ID and the interface's path.</summary>
        private static List<KeyValuePair<string, string>> Interfaces(Guid kind)
        {
            var result = new List<KeyValuePair<string, string>>();
            IntPtr set = SetupDiGetClassDevsW(ref kind, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (set == INVALID_HANDLE_VALUE) return result;
            try
            {
                var iface = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                var id = new StringBuilder(512);
                for (int i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref kind, i, ref iface); i++)
                {
                    var data = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                    SetupDiGetDeviceInterfaceDetailW(set, ref iface, IntPtr.Zero, 0, out int size, ref data);
                    if (size <= 0) continue;
                    IntPtr detail = Marshal.AllocHGlobal(size);
                    try
                    {
                        // SP_DEVICE_INTERFACE_DETAIL_DATA_W: cbSize is 8 on 64-bit Windows and 6 on 32-bit.
                        Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                        if (!SetupDiGetDeviceInterfaceDetailW(set, ref iface, detail, size, out _, ref data)) continue;
                        string path = Marshal.PtrToStringUni(detail + 4);
                        if (SetupDiGetDeviceInstanceIdW(set, ref data, id, id.Capacity, out _))
                            result.Add(new KeyValuePair<string, string>(id.ToString(), path));
                    }
                    finally { Marshal.FreeHGlobal(detail); }
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
            }
            return result;
        }

        /// <summary>The storage device type and number of a disk, drive or volume path, as one key; null if it has none.</summary>
        private static long? StorageNumber(string path)
        {
            // No access rights are asked for: the query needs none, and so needs no administrator rights.
            using (var handle = CreateFileW(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                if (handle.IsInvalid) return null;
                var number = new STORAGE_DEVICE_NUMBER();
                if (!DeviceIoControl(handle, IOCTL_STORAGE_GET_DEVICE_NUMBER, IntPtr.Zero, 0, out number,
                        Marshal.SizeOf<STORAGE_DEVICE_NUMBER>(), out _, IntPtr.Zero)) return null;
                return ((long)number.DeviceType << 32) | number.DeviceNumber;
            }
        }

        public static string ProblemText(int code)
        {
            switch (code)
            {
                case 1: return "Not configured";
                case 3: return "Driver may be corrupt";
                case 10: return "Cannot start";
                case 12: return "Not enough resources";
                case 14: return "Needs a restart";
                case 18: return "Drivers need reinstalling";
                case 19: return "Registry problem";
                case 21: return "Being removed";
                case 22: return "Disabled";
                case 24: return "Not present or not working";
                case 28: return "Drivers not installed";
                case 29: return "Disabled by firmware";
                case 31: return "Driver failed to load";
                case 32: return "Driver service disabled";
                case 37: return "Driver failed";
                case 39: return "Driver missing or corrupt";
                case 43: return "Stopped: reported problems";
                case 45: return "Not connected";
                case 47: return "Ready to remove";
                case 48: return "Driver blocked";
                case 52: return "Driver not signed";
                default: return $"Problem (code {code})";
            }
        }

        /// <summary>Opens Windows' own Properties sheet for a device, as Device Manager shows it.</summary>
        public static void ShowProperties(string instanceId)
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("rundll32.exe",
                "devmgr.dll,DeviceProperties_RunDLL /DeviceID \"" + instanceId + "\"") { UseShellExecute = false });
        }

        // ---- Device type icons: the ones Device Manager shows, from SetupAPI's class image list ----

        private static SP_CLASSIMAGELIST_DATA classImages;
        private static bool classImagesLoaded;

        /// <summary>
        /// Fills an image list with the system's device type icons. Its indexes are those
        /// <see cref="ClassImageIndex"/> returns. False when the system's icons cannot be had.
        /// </summary>
        public static bool LoadClassIcons(ImageList list)
        {
            if (!classImagesLoaded)
            {
                classImages.cbSize = Marshal.SizeOf<SP_CLASSIMAGELIST_DATA>();
                if (!SetupDiGetClassImageList(ref classImages)) return false;
                classImagesLoaded = true;
            }
            int count = ImageList_GetImageCount(classImages.ImageList);
            list.Images.Clear();
            for (int i = 0; i < count; i++)
            {
                IntPtr icon = ImageList_GetIcon(classImages.ImageList, i, 0);
                if (icon == IntPtr.Zero)
                {
                    list.Images.Add(new Bitmap(list.ImageSize.Width, list.ImageSize.Height));
                    continue;
                }
                // The image list scales what it is given to its own size.
                using (Icon managed = Icon.FromHandle(icon))
                    list.Images.Add(managed.ToBitmap());
                NativeMethods.DestroyIcon(icon);
            }
            return true;
        }

        /// <summary>The image list index of a device type's icon, once LoadClassIcons has run; -1 if none.</summary>
        public static int ClassImageIndex(Guid classGuid)
        {
            if (!classImagesLoaded) return -1;
            return SetupDiGetClassImageIndex(ref classImages, ref classGuid, out int index) ? index : -1;
        }

        private static string ClassDescription(Guid guid, Dictionary<Guid, string> cache)
        {
            if (guid == Guid.Empty) return "";
            if (cache.TryGetValue(guid, out string name)) return name;
            var text = new StringBuilder(256);
            name = SetupDiGetClassDescriptionW(ref guid, text, text.Capacity, out _) ? text.ToString() : "";
            cache[guid] = name;
            return name;
        }

        private static bool IsNoDisplayClass(Guid guid, Dictionary<Guid, bool> cache)
        {
            if (guid == Guid.Empty) return false;
            if (cache.TryGetValue(guid, out bool hidden)) return hidden;
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\" + guid.ToString("B")))
                    hidden = key?.GetValue("NoDisplayClass") != null;
            }
            catch (Exception) { hidden = false; }
            cache[guid] = hidden;
            return hidden;
        }

        // ---- Property reading ----

        private static bool Read(IntPtr set, ref SP_DEVINFO_DATA data, DEVPROPKEY key, ref byte[] buffer, out uint type, out int size)
        {
            if (SetupDiGetDevicePropertyW(set, ref data, ref key, out type, buffer, buffer.Length, out size, 0)) return true;
            if (Marshal.GetLastWin32Error() != ERROR_INSUFFICIENT_BUFFER || size <= buffer.Length) return false;
            buffer = new byte[size];
            return SetupDiGetDevicePropertyW(set, ref data, ref key, out type, buffer, buffer.Length, out size, 0);
        }

        private static string ReadString(IntPtr set, ref SP_DEVINFO_DATA data, DEVPROPKEY key, ref byte[] buffer)
        {
            if (!Read(set, ref data, key, ref buffer, out uint type, out int size) || type != DEVPROP_TYPE_STRING) return null;
            return Encoding.Unicode.GetString(buffer, 0, size).TrimEnd('\0').Trim();
        }

        private static string[] ReadStrings(IntPtr set, ref SP_DEVINFO_DATA data, DEVPROPKEY key, ref byte[] buffer)
        {
            if (!Read(set, ref data, key, ref buffer, out uint type, out int size) || type != DEVPROP_TYPE_STRING_LIST) return null;
            return Encoding.Unicode.GetString(buffer, 0, size).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static DateTime? ReadDate(IntPtr set, ref SP_DEVINFO_DATA data, DEVPROPKEY key, ref byte[] buffer)
        {
            if (!Read(set, ref data, key, ref buffer, out uint type, out int size) || type != DEVPROP_TYPE_FILETIME || size < 8) return null;
            long ticks = BitConverter.ToInt64(buffer, 0);
            if (ticks <= 0) return null;
            try { return DateTime.FromFileTime(ticks); }
            catch (ArgumentOutOfRangeException) { return null; }
        }

        private static uint? ReadUInt(IntPtr set, ref SP_DEVINFO_DATA data, DEVPROPKEY key, ref byte[] buffer)
        {
            if (!Read(set, ref data, key, ref buffer, out uint type, out int size) || type != DEVPROP_TYPE_UINT32 || size < 4) return null;
            return BitConverter.ToUInt32(buffer, 0);
        }

        private static bool? ReadBool(IntPtr set, ref SP_DEVINFO_DATA data, DEVPROPKEY key, ref byte[] buffer)
        {
            if (!Read(set, ref data, key, ref buffer, out uint type, out int size) || type != DEVPROP_TYPE_BOOLEAN || size < 1) return null;
            return buffer[0] != 0;
        }

        // ---- SetupAPI ----

        private const int DIGCF_PRESENT = 0x2, DIGCF_ALLCLASSES = 0x4, DIGCF_DEVICEINTERFACE = 0x10;
        private const uint IOCTL_STORAGE_GET_DEVICE_NUMBER = 0x2D1080;
        private const int DISPLAY_DEVICE_ATTACHED_TO_DESKTOP = 0x1, DISPLAY_DEVICE_ACTIVE = 0x1, EDD_GET_DEVICE_INTERFACE_NAME = 0x1;
        private const int ENUM_CURRENT_SETTINGS = -1, MONITOR_DEFAULTTONULL = 0;
        private const int ERROR_INSUFFICIENT_BUFFER = 122;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);
        private const uint DEVPROP_TYPE_UINT32 = 0x7, DEVPROP_TYPE_FILETIME = 0x10, DEVPROP_TYPE_BOOLEAN = 0x11,
                           DEVPROP_TYPE_STRING = 0x12, DEVPROP_TYPE_STRING_LIST = 0x2012;
        private const uint DN_HAS_PROBLEM = 0x400, DN_NO_SHOW_IN_DM = 0x40000000;
        private const int CM_PROB_DISABLED = 22, CM_PROB_HARDWARE_DISABLED = 29, CM_PROB_PHANTOM = 45;

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA
        {
            public int cbSize;
            public Guid ClassGuid;
            public int DevInst;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVICE_INTERFACE_DATA
        {
            public int cbSize;
            public Guid InterfaceClassGuid;
            public int Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DISPLAY_DEVICE
        {
            public int cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
            public int StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
            public uint dmFields;
            public int dmPositionX, dmPositionY;
            public uint dmDisplayOrientation, dmDisplayFixedOutput;
            public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public ushort dmLogPixels;
            public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
            public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct STORAGE_DEVICE_NUMBER
        {
            public uint DeviceType;
            public uint DeviceNumber;
            public uint PartitionNumber;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DEVPROPKEY
        {
            public Guid fmtid;
            public uint pid;
            public DEVPROPKEY(string guid, uint pid) { fmtid = new Guid(guid); this.pid = pid; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_CLASSIMAGELIST_DATA
        {
            public int cbSize;
            public IntPtr ImageList;
            public IntPtr Reserved;
        }

        private const string DeviceProps = "a45c254e-df1c-4efd-8020-67d146a850e0";
        private static readonly DEVPROPKEY DeviceDesc = new DEVPROPKEY(DeviceProps, 2);
        private static readonly DEVPROPKEY HardwareIdsKey = new DEVPROPKEY(DeviceProps, 3);
        private static readonly DEVPROPKEY Service = new DEVPROPKEY(DeviceProps, 6);
        private static readonly DEVPROPKEY ClassKey = new DEVPROPKEY(DeviceProps, 9);
        private static readonly DEVPROPKEY Manufacturer = new DEVPROPKEY(DeviceProps, 13);
        private static readonly DEVPROPKEY FriendlyName = new DEVPROPKEY(DeviceProps, 14);
        private static readonly DEVPROPKEY LocationInfo = new DEVPROPKEY(DeviceProps, 15);
        private static readonly DEVPROPKEY PdoNameKey = new DEVPROPKEY(DeviceProps, 16);
        private static readonly DEVPROPKEY EnumeratorName = new DEVPROPKEY(DeviceProps, 24);
        private const string NodeProps = "4340a6c5-93fa-4706-972c-7b648008a5a7";
        private static readonly DEVPROPKEY DevNodeStatus = new DEVPROPKEY(NodeProps, 2);
        private static readonly DEVPROPKEY ProblemCodeKey = new DEVPROPKEY(NodeProps, 3);
        private static readonly DEVPROPKEY Parent = new DEVPROPKEY(NodeProps, 8);
        private static readonly DEVPROPKEY IsPresent = new DEVPROPKEY("540b947e-8b40-45bc-a8a2-6a0b894cbda2", 5);
        private static readonly DEVPROPKEY BiosDeviceName = new DEVPROPKEY("540b947e-8b40-45bc-a8a2-6a0b894cbda2", 10);
        private const string DateProps = "83da6326-97a6-4088-9453-a1923f573b29";
        private static readonly DEVPROPKEY InstallDate = new DEVPROPKEY(DateProps, 100);
        private static readonly DEVPROPKEY FirstInstallDate = new DEVPROPKEY(DateProps, 101);
        private static readonly DEVPROPKEY LastArrivalDate = new DEVPROPKEY(DateProps, 102);
        private static readonly DEVPROPKEY LastRemovalDate = new DEVPROPKEY(DateProps, 103);
        private const string DriverProps = "a8b865dd-2e3d-4094-ad97-e593a70c75d6";
        private static readonly DEVPROPKEY DriverDate = new DEVPROPKEY(DriverProps, 2);
        private static readonly DEVPROPKEY DriverVersion = new DEVPROPKEY(DriverProps, 3);
        private static readonly DEVPROPKEY DriverProvider = new DEVPROPKEY(DriverProps, 9);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string enumerator, IntPtr parent, int flags);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string enumerator, IntPtr parent, int flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr data, ref Guid interfaceGuid, int index, ref SP_DEVICE_INTERFACE_DATA iface);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref SP_DEVICE_INTERFACE_DATA iface, IntPtr detail, int size, out int required, ref SP_DEVINFO_DATA data);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle device, uint code, IntPtr input, int inputSize,
            out STORAGE_DEVICE_NUMBER output, int outputSize, out int returned, IntPtr overlapped);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplayDevicesW(string device, int index, ref DISPLAY_DEVICE info, int flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplaySettingsW(string device, int mode, ref DEVMODE info);

        private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr(-4);

        [DllImport("user32.dll")]
        private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT point, int flags);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, StringBuilder volumeName, int size);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetVolumePathNamesForVolumeNameW(string volumeName, char[] paths, int size, out int required);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInfo(IntPtr set, int index, ref SP_DEVINFO_DATA data);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref SP_DEVINFO_DATA data, StringBuilder id, int size, out int required);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiGetDevicePropertyW(IntPtr set, ref SP_DEVINFO_DATA data, ref DEVPROPKEY key,
            out uint type, byte[] buffer, int size, out int required, int flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetClassDescriptionW(ref Guid classGuid, StringBuilder description, int size, out int required);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiGetClassImageList(ref SP_CLASSIMAGELIST_DATA data);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiGetClassImageIndex(ref SP_CLASSIMAGELIST_DATA data, ref Guid classGuid, out int index);

        [DllImport("comctl32.dll")]
        private static extern int ImageList_GetImageCount(IntPtr list);

        [DllImport("comctl32.dll")]
        private static extern IntPtr ImageList_GetIcon(IntPtr list, int index, int flags);
    }
}
