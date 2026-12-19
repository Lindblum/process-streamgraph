using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace ProcessStreamgraph
{
    /// <summary>
    /// Names devices from the vendor and product IDs in their hardware IDs, and finds Bluetooth devices'
    /// addresses in their instance IDs. Devices report their IDs but seldom their model: a DualShock 4
    /// calls itself "Wireless Controller", and only its product ID says which one it is.
    /// </summary>
    internal static class DeviceModels
    {
        // Products known by their USB vendor and product IDs, which Bluetooth devices report too.
        private static readonly Dictionary<uint, string> Known = new Dictionary<uint, string>
        {
            // Sony
            [Key(0x054C, 0x0268)] = "Sony DualShock 3 (CECH-ZC2)",
            [Key(0x054C, 0x03D5)] = "Sony PlayStation Move (CECH-ZCM1)",
            [Key(0x054C, 0x05C4)] = "Sony DualShock 4 (CUH-ZCT1)",
            [Key(0x054C, 0x09CC)] = "Sony DualShock 4 (CUH-ZCT2)",
            [Key(0x054C, 0x0BA0)] = "Sony DualShock 4 USB Wireless Adaptor (CUH-ZWA1)",
            [Key(0x054C, 0x0CE6)] = "Sony DualSense (CFI-ZCT1)",
            [Key(0x054C, 0x0DF2)] = "Sony DualSense Edge (CFI-ZCP1)",
            // Microsoft
            [Key(0x045E, 0x028E)] = "Xbox 360 Controller",
            [Key(0x045E, 0x0719)] = "Xbox 360 Wireless Receiver for Windows",
            [Key(0x045E, 0x02D1)] = "Xbox One Controller (1537)",
            [Key(0x045E, 0x02DD)] = "Xbox One Controller (1697)",
            [Key(0x045E, 0x02E3)] = "Xbox One Elite Controller (1698)",
            [Key(0x045E, 0x02EA)] = "Xbox One S Controller (1708)",
            [Key(0x045E, 0x02E0)] = "Xbox One S Controller (1708)",
            [Key(0x045E, 0x02FD)] = "Xbox One S Controller (1708)",
            [Key(0x045E, 0x0B00)] = "Xbox Elite Series 2 Controller (1797)",
            [Key(0x045E, 0x0B05)] = "Xbox Elite Series 2 Controller (1797)",
            [Key(0x045E, 0x0B12)] = "Xbox Series X|S Controller (1914)",
            [Key(0x045E, 0x0B13)] = "Xbox Series X|S Controller (1914)",
            [Key(0x045E, 0x02E6)] = "Xbox Wireless Adapter for Windows (1713)",
            [Key(0x045E, 0x02FE)] = "Xbox Wireless Adapter for Windows (1790)",
            // Nintendo
            [Key(0x057E, 0x0306)] = "Nintendo Wii Remote (RVL-CNT-01)",
            [Key(0x057E, 0x0330)] = "Nintendo Wii Remote Plus (RVL-CNT-01-TR)",
            [Key(0x057E, 0x0337)] = "Nintendo GameCube Controller Adapter (WUP-028)",
            [Key(0x057E, 0x2006)] = "Nintendo Joy-Con (L)",
            [Key(0x057E, 0x2007)] = "Nintendo Joy-Con (R)",
            [Key(0x057E, 0x2009)] = "Nintendo Switch Pro Controller",
            // Logitech
            [Key(0x046D, 0xC21D)] = "Logitech Gamepad F310",
            [Key(0x046D, 0xC21E)] = "Logitech Gamepad F510",
            [Key(0x046D, 0xC21F)] = "Logitech Wireless Gamepad F710",
            [Key(0x046D, 0xC24F)] = "Logitech G29 Racing Wheel",
            [Key(0x046D, 0xC262)] = "Logitech G920 Racing Wheel",
            // Valve
            [Key(0x28DE, 0x1102)] = "Valve Steam Controller",
            [Key(0x28DE, 0x1142)] = "Valve Steam Controller Wireless Receiver",
            [Key(0x28DE, 0x1205)] = "Valve Steam Deck Controls",
        };

        private static uint Key(int vendor, int product) => (uint)vendor << 16 | (uint)product;

        // USB and HID: VID_054C&PID_09CC. Bluetooth: VID&0002054c_PID&09cc, where the digits before the last
        // four say whose numbering the vendor ID follows: 2 for USB's, the one the table uses, 1 for Bluetooth's.
        private static readonly Regex UsbIds = new Regex(@"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex BluetoothIds = new Regex(@"VID&([0-9A-F]{1,4})([0-9A-F]{4})_PID&([0-9A-F]{4})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        // A Bluetooth device's address, twelve hex digits, in its instance ID: BTHENUM\DEV_7501E1A894F6\...,
        // BTHENUM\{service}_VID&..._PID&...\7&1cd68f76&0&7501E1A894F6_C00000000, or BTHLE\Dev_7501e1a894f6\...
        private static readonly Regex AddressInId = new Regex(@"(?:^BTH(?:ENUM|LE)\\DEV_|&)([0-9A-F]{12})(?:_|\\|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>The USB vendor and product IDs in a device's IDs, or null when it reports none.</summary>
        public static (int Vendor, int Product)? UsbIdsOf(DeviceInfo d)
        {
            foreach (string id in Ids(d))
            {
                Match m = UsbIds.Match(id);
                if (m.Success) return (Hex(m.Groups[1].Value), Hex(m.Groups[2].Value));
                m = BluetoothIds.Match(id);
                if (m.Success && Hex(m.Groups[1].Value) == 2) return (Hex(m.Groups[2].Value), Hex(m.Groups[3].Value));
            }
            return null;
        }

        /// <summary>The device's product name when its IDs are those of a known product; otherwise empty.</summary>
        public static string ModelOf(DeviceInfo d)
        {
            var ids = UsbIdsOf(d);
            return ids.HasValue && Known.TryGetValue(Key(ids.Value.Vendor, ids.Value.Product), out string name) ? name : "";
        }

        /// <summary>The Bluetooth address in a device's instance ID, as 75:01:E1:A8:94:F6; otherwise empty.</summary>
        public static string AddressInInstanceId(string instanceId)
        {
            if (!instanceId.StartsWith("BTH", StringComparison.OrdinalIgnoreCase)) return "";
            Match m = AddressInId.Match(instanceId);
            if (!m.Success) return "";
            string hex = m.Groups[1].Value.ToUpperInvariant();
            // The Bluetooth radio's own services carry an address of all zeros.
            if (hex.Trim('0').Length == 0) return "";
            return string.Join(":", hex.Substring(0, 2), hex.Substring(2, 2), hex.Substring(4, 2), hex.Substring(6, 2), hex.Substring(8, 2), hex.Substring(10, 2));
        }

        /// <summary>
        /// Gives every device its model and Bluetooth address. A device on a Bluetooth link, such as the game
        /// controller under "Bluetooth HID Device", gets the link's address; and the link, which reports no
        /// product ID, gets the model its services report.
        /// </summary>
        public static void Add(List<DeviceInfo> devices)
        {
            var byId = new Dictionary<string, DeviceInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (DeviceInfo d in devices) byId[d.InstanceId] = d;
            foreach (DeviceInfo d in devices)
            {
                d.Model = ModelOf(d);
                d.BluetoothAddress = AddressInInstanceId(d.InstanceId);
            }
            foreach (DeviceInfo d in devices)
            {
                if (d.BluetoothAddress.Length > 0) continue;
                // A few levels up at most: the HID device sits under its Bluetooth service, which sits under the link.
                DeviceInfo up = d;
                for (int level = 0; level < 4 && byId.TryGetValue(up.ParentId, out up); level++)
                {
                    if (up.BluetoothAddress.Length == 0) continue;
                    d.BluetoothAddress = up.BluetoothAddress;
                    break;
                }
            }
            var modelByAddress = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (DeviceInfo d in devices)
                if (d.BluetoothAddress.Length > 0 && d.Model.Length > 0 && !modelByAddress.ContainsKey(d.BluetoothAddress))
                    modelByAddress[d.BluetoothAddress] = d.Model;
            foreach (DeviceInfo d in devices)
                if (d.Model.Length == 0 && d.BluetoothAddress.Length > 0 && modelByAddress.TryGetValue(d.BluetoothAddress, out string model))
                    d.Model = model;
        }

        private static IEnumerable<string> Ids(DeviceInfo d)
        {
            yield return d.InstanceId;
            foreach (string id in d.HardwareIds) yield return id;
        }

        private static int Hex(string text) => int.Parse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    }
}
