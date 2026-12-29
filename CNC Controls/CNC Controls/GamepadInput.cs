/*
 * GamepadInput.cs - part of CNC Controls library
 *
 * Owns the Xbox controller input stack (ControllerService + ControllerMapper) for the application.
 *
 * This lives client-side, with the keyboard handler, because a gamepad is a human input device sitting on
 * the operator's desk - not machine logic. Its output (a JogCommand, a realtime byte) is what crosses to
 * the controller; the polling and button mapping do not. XInput is also a Windows P/Invoke
 * (xinput1_4.dll), which compiles anywhere but throws DllNotFoundException off Windows, so keeping it in
 * CNC.Core would have left a hidden platform dependency there.
 *
 * Ownership moved here from GrblViewModel's constructor, which is also a fix: EVERY GrblViewModel built
 * one and called Start(), and ioSender XL constructs three (the main model plus the throwaway ones in
 * OffsetView and ToolView) - so three 60Hz XInput pollers ran, two of them feeding mappers that were
 * inert anyway (ControllerMapper gates on GrblState != Unknown). There is now exactly one, attached to
 * the main model.
 */

using CNC.Core;

namespace CNC.Controls
{
    /// <summary>
    /// Battery level of the connected Xbox controller, as shown under the jog pad and on the run strip. XInput
    /// only gives four steps, shown as a word; over Bluetooth LE there is a percentage. No pad, a wired pad, or
    /// a pad that does not report its battery all read as not known, and nothing is shown.
    /// </summary>
    public class GamepadBattery : ViewModelBase
    {
        private XInputBatteryLevel? level;
        private int? percent;

        public bool IsKnown { get { return level != null; } }
        public bool IsLow { get { return level != null && level <= XInputBatteryLevel.Low; } }
        public string Level { get { return level == null ? string.Empty : level.ToString(); } }
        /// <summary>What to show: the percentage when there is one, otherwise the step.</summary>
        public string Text { get { return level != null && percent != null ? percent + "%" : Level; } }

        public void Set(XInputBatteryLevel? value, int? percentage = null)
        {
            if (level == value && percent == percentage)
                return;
            level = value;
            percent = percentage;
            OnPropertyChanged(nameof(IsKnown));
            OnPropertyChanged(nameof(IsLow));
            OnPropertyChanged(nameof(Level));
            OnPropertyChanged(nameof(Text));
        }
    }

    public static class GamepadInput
    {
        /// <summary>Polling/button-edge service. Null until Attach has run (or if XInput is unavailable).</summary>
        public static ControllerService Service { get; private set; }

        /// <summary>The pad's battery, for display. Never null; IsKnown is false until there is a real reading.</summary>
        public static GamepadBattery Battery { get; } = new GamepadBattery();

        /// <summary>Button -> action mapping driving jog and realtime commands.</summary>
        public static ControllerMapper Mapper { get; private set; }

        /// <summary>
        /// Bind gamepad input to the application's main model. Called once, from MainWindow, at the point
        /// the main GrblViewModel is registered. Safe to call again - subsequent calls are ignored.
        /// </summary>
        public static void Attach(GrblViewModel model)
        {
            if (Service != null || model == null)
                return;

            try
            {
                Service = new ControllerService();
                Mapper = new ControllerMapper(model, Service);
                Service.Start();
            }
            catch
            {
                // XInput unavailable (no runtime, not Windows) - controller support simply stays inert,
                // which is what the original construction site did with its own catch.
                Service = null;
                Mapper = null;
            }
        }
    }
}
