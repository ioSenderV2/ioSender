/*
 * XInput.cs - part of CNC Controls library for Grbl
 *
 * Minimal P/Invoke wrapper around the Windows XInput API for Xbox controllers.
 * No third-party dependency - calls xinput1_4.dll directly (with a 9_1_0 fallback).
 *
 */

using System;
using System.Runtime.InteropServices;

namespace CNC.Controls
{
    [Flags]
    public enum XInputButton : ushort
    {
        None = 0x0000,
        DPadUp = 0x0001,
        DPadDown = 0x0002,
        DPadLeft = 0x0004,
        DPadRight = 0x0008,
        Start = 0x0010,
        Back = 0x0020,
        LeftThumb = 0x0040,
        RightThumb = 0x0080,
        LeftShoulder = 0x0100,
        RightShoulder = 0x0200,
        A = 0x1000,
        B = 0x2000,
        X = 0x4000,
        Y = 0x8000
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XInputGamepad
    {
        public ushort wButtons;
        public byte bLeftTrigger;
        public byte bRightTrigger;
        public short sThumbLX;
        public short sThumbLY;
        public short sThumbRX;
        public short sThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XInputState
    {
        public uint dwPacketNumber;
        public XInputGamepad Gamepad;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XInputVibration
    {
        public ushort wLeftMotorSpeed;
        public ushort wRightMotorSpeed;
    }

    /// <summary>What powers the controller (XINPUT_BATTERY_INFORMATION.BatteryType).</summary>
    public enum XInputBatteryType : byte
    {
        Disconnected = 0x00,
        Wired = 0x01,
        Alkaline = 0x02,
        NiMH = 0x03,
        Unknown = 0xFF
    }

    /// <summary>Coarse battery level (XINPUT_BATTERY_INFORMATION.BatteryLevel). Only meaningful for a battery type.</summary>
    public enum XInputBatteryLevel : byte
    {
        Empty = 0x00,
        Low = 0x01,
        Medium = 0x02,
        Full = 0x03
    }

    /// <summary>Thin managed wrapper over XInput. All methods are safe to call when no controller is present.</summary>
    public static class XInput
    {
        public const int MaxControllers = 4;             // XInput supports up to 4
        public const short ThumbMax = 32767;
        public const byte TriggerMax = 255;

        private const uint ERROR_SUCCESS = 0;

        [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
        private static extern uint XInputGetState14(uint dwUserIndex, out XInputState pState);

        [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
        private static extern uint XInputGetState910(uint dwUserIndex, out XInputState pState);

        [DllImport("xinput1_4.dll", EntryPoint = "XInputSetState")]
        private static extern uint XInputSetState14(uint dwUserIndex, ref XInputVibration pVibration);

        [DllImport("xinput9_1_0.dll", EntryPoint = "XInputSetState")]
        private static extern uint XInputSetState910(uint dwUserIndex, ref XInputVibration pVibration);

        // xinput1_4 ships with Windows 8+. Probe once and fall back to the 9_1_0 redist if absent.
        private static bool? use14 = null;
        private static bool Use14
        {
            get
            {
                if (use14 == null)
                {
                    try
                    {
                        XInputState s;
                        XInputGetState14(0, out s);
                        use14 = true;
                    }
                    catch (DllNotFoundException)
                    {
                        use14 = false;
                    }
                }
                return use14.Value;
            }
        }

        /// <summary>True if XInput is available at all on this machine.</summary>
        public static bool IsAvailable
        {
            get
            {
                try { return Use14 || Probe910(); }
                catch { return false; }
            }
        }

        private static bool Probe910()
        {
            try { XInputState s; XInputGetState910(0, out s); return true; }
            catch (DllNotFoundException) { return false; }
        }

        // All XInput calls are serialized: the UI poll timer (60 Hz) and the analog-jog background
        // thread (15 Hz) both call GetState, and Microsoft documents no thread-safety guarantee for
        // XInputGetState. A collision was one candidate for a controller that "disconnected" mid-use
        // (2026-12-21, during analog Y jogging); the calls are sub-millisecond, so the lock is free.
        private static readonly object xinputLock = new object();

        [DllImport("xinput1_4.dll", EntryPoint = "XInputGetBatteryInformation")]
        private static extern uint XInputGetBatteryInformation14(uint dwUserIndex, byte devType, out XInputBatteryInformation pBatteryInformation);

        private const byte BATTERY_DEVTYPE_GAMEPAD = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct XInputBatteryInformation
        {
            public byte BatteryType;
            public byte BatteryLevel;
        }

        /// <summary>Error code 0x48F: the slot has no connected controller.</summary>
        public const uint ErrorDeviceNotConnected = 0x48F;

        /// <summary>Reads controller <paramref name="index"/> (0-3). Returns false if not connected.</summary>
        public static bool GetState(int index, out XInputState state)
        {
            uint error;
            return GetState(index, out state, out error);
        }

        /// <summary>
        /// Reads controller <paramref name="index"/> (0-3), exposing the raw XInput result code so a
        /// failure can be diagnosed (0x48F = not connected; anything else is a driver-level surprise;
        /// 0xFFFFFFFF here = the XInput DLL itself is missing).
        /// </summary>
        public static bool GetState(int index, out XInputState state, out uint error)
        {
            state = default(XInputState);
            error = ErrorDeviceNotConnected;

            if (index < 0 || index >= MaxControllers)
                return false;

            try
            {
                lock (xinputLock)
                    error = Use14 ? XInputGetState14((uint)index, out state)
                                  : XInputGetState910((uint)index, out state);
                return error == ERROR_SUCCESS;
            }
            catch (DllNotFoundException)
            {
                error = 0xFFFFFFFF;
                return false;
            }
        }

        /// <summary>
        /// Reads the controller's battery state (xinput1_4 only - the 9_1_0 redist has no battery
        /// call). Returns false when the information is not available; an unavailable or Unknown
        /// reading must stay unknown - never invent a level from it.
        /// </summary>
        public static bool GetBatteryInfo(int index, out XInputBatteryType type, out XInputBatteryLevel level)
        {
            type = XInputBatteryType.Unknown;
            level = XInputBatteryLevel.Empty;

            if (index < 0 || index >= MaxControllers || !Use14)
                return false;

            try
            {
                XInputBatteryInformation info;
                uint result;
                lock (xinputLock)
                    result = XInputGetBatteryInformation14((uint)index, BATTERY_DEVTYPE_GAMEPAD, out info);
                if (result != ERROR_SUCCESS)
                    return false;
                type = (XInputBatteryType)info.BatteryType;
                level = (XInputBatteryLevel)info.BatteryLevel;
                return true;
            }
            catch (DllNotFoundException)
            {
                return false;
            }
            catch (EntryPointNotFoundException)
            {
                return false;
            }
        }

        /// <summary>Sets the rumble motors (0..65535). No-op if the controller is gone.</summary>
        public static void SetVibration(int index, ushort leftMotor, ushort rightMotor)
        {
            if (index < 0 || index >= MaxControllers)
                return;

            var v = new XInputVibration { wLeftMotorSpeed = leftMotor, wRightMotorSpeed = rightMotor };

            try
            {
                lock (xinputLock)
                {
                    if (Use14)
                        XInputSetState14((uint)index, ref v);
                    else
                        XInputSetState910((uint)index, ref v);
                }
            }
            catch (DllNotFoundException)
            {
            }
        }
    }
}
