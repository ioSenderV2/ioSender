/*
 * BluetoothBattery.cs - part of CNC Controls library for Grbl
 *
 * Battery percentage of an Xbox controller connected over Bluetooth LE.
 *
 * XInputGetBatteryInformation answers "disconnected" for these: measured 2026-12-28 on an Xbox One S pad
 * after its firmware update moved it to Bluetooth LE. Windows still reads the battery and stores the
 * percentage on the Bluetooth device, which is the number its own Settings page shows.
 */

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace CNC.Controls
{
    public static class BluetoothBattery
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct DEVPROPKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        private const uint CM_GETIDLIST_FILTER_ENUMERATOR = 0x00000001;
        private const uint CM_GETIDLIST_FILTER_PRESENT = 0x00000100;
        private const uint DEVPROP_TYPE_BYTE = 0x00000003;

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_ID_List_SizeW")]
        private static extern uint CM_Get_Device_ID_List_Size(out uint length, string filter, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_ID_ListW")]
        private static extern uint CM_Get_Device_ID_List(string filter, [Out] char[] buffer, uint length, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Locate_DevNodeW")]
        private static extern uint CM_Locate_DevNode(out uint devInst, string deviceId, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_DevNode_PropertyW")]
        private static extern uint CM_Get_DevNode_Property(uint devInst, ref DEVPROPKEY key, out uint type, [Out] byte[] buffer, ref uint size, uint flags);

        // The controller's own HID device: Microsoft's vendor id, its Bluetooth address, and XInput's "IG_".
        private static readonly Regex controllerHid = new Regex(@"VID_045E&.*&([0-9A-F]{12})&IG_", RegexOptions.IgnoreCase);

        /// <summary>
        /// Reads the level of the one Xbox controller connected over Bluetooth LE. False when there is none,
        /// when there is more than one (which of them is jogging is not known here), or when Windows has no
        /// reading. The value is never guessed.
        /// </summary>
        public static bool TryGetPercent(out int percent)
        {
            percent = 0;
            try
            {
                string address = null;
                foreach (string id in PresentDevices("HID"))
                {
                    var m = controllerHid.Match(id);
                    if (!m.Success)
                        continue;
                    if (address != null && !address.Equals(m.Groups[1].Value, StringComparison.OrdinalIgnoreCase))
                        return false;
                    address = m.Groups[1].Value;
                }
                if (address == null)
                    return false;

                foreach (string id in PresentDevices("BTHLE"))
                {
                    uint devInst, type, size = 1;
                    var value = new byte[1];
                    var key = new DEVPROPKEY { fmtid = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), pid = 2 };

                    if (id.StartsWith(@"BTHLE\DEV_" + address, StringComparison.OrdinalIgnoreCase) &&
                         CM_Locate_DevNode(out devInst, id, 0) == 0 &&
                          CM_Get_DevNode_Property(devInst, ref key, out type, value, ref size, 0) == 0 &&
                           type == DEVPROP_TYPE_BYTE && value[0] <= 100)
                    {
                        percent = value[0];
                        return true;
                    }
                }
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }

            return false;
        }

        private static IEnumerable<string> PresentDevices(string enumerator)
        {
            const uint flags = CM_GETIDLIST_FILTER_ENUMERATOR | CM_GETIDLIST_FILTER_PRESENT;
            uint length;
            if (CM_Get_Device_ID_List_Size(out length, enumerator, flags) != 0 || length == 0)
                return new string[0];
            var buffer = new char[length];
            if (CM_Get_Device_ID_List(enumerator, buffer, length, flags) != 0)
                return new string[0];
            return new string(buffer).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
        }
    }
}
