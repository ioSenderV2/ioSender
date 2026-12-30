/*
 * TouchPlateCheckDialog.xaml.cs - part of CNC Controls library
 *
 * Asks the operator to touch the plate to the tool before a touch plate probe, and only lets the probe start
 * once the controller has reported the contact and then its release. A plate with a loose lead looks the same
 * as one that has not been reached yet, so without this the tool drives into it.
 */

using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CNC.Core;

namespace CNC.Controls
{
    public partial class TouchPlateCheckDialog : Window
    {
        private readonly GrblViewModel model;
        private bool listening, touched;

        private TouchPlateCheckDialog(GrblViewModel model)
        {
            InitializeComponent();
            DialogScaling.Apply(this);
            this.model = model;

            // The contact only arrives in a status report, and polling is turned off when the Job tab is left:
            // 2026-12-29, straight from there to a fixture's Test, two good plates were never seen.
            model.Poller.SetState(AppConfig.Settings.Base.PollInterval);

            // With a tool setter the reported pin is whichever input is selected, and an interrupted tool
            // change can leave the setter's. Readings are ignored until the switch has had time to be reported.
            if (GrblInfo.HasToolSetter)
                model.ExecuteCommand(string.Format(GrblCommand.ProbeSelect, 0));

            var settle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
            settle.Tick += (s, e) => { settle.Stop(); listening = true; Update(); };

            Loaded += (s, e) => { model.PropertyChanged += Model_PropertyChanged; settle.Start(); };
            Closed += (s, e) => { settle.Stop(); model.PropertyChanged -= Model_PropertyChanged; };
        }

        /// <summary>
        /// True when a touch plate probe may start: the plate was shown to work, or the check does not apply
        /// (switched off in App settings, not a touch plate, or a simulator, which has no plate to touch).
        /// </summary>
        public static bool Confirm(GrblViewModel model, Window owner, bool touchPlate)
        {
            if (!touchPlate || SpindleLock.OnSimulator || !AppConfig.Settings.Base.CheckTouchPlate)
                return true;

            var dlg = new TouchPlateCheckDialog(model);
            if (owner != null && owner.IsLoaded)
                dlg.Owner = owner;
            else
                dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            bool ok = dlg.ShowDialog() == true;
            DebugLog.Write("run", "Touch plate check: " + (ok ? "contact and release seen" : "cancelled, contact seen=" + dlg.touched));
            if (!ok)
                model.Message = "Cancelled at the touch plate check - nothing was sent.";
            return ok;
        }

        private void Model_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(GrblViewModel.Signals))
                Update();
        }

        private void Update()
        {
            if (!listening)
                return;

            bool contact = model.Signals.Value.HasFlag(Signals.Probe);
            touched |= contact;

            btnOk.IsEnabled = touched && !contact;
            lamp.Fill = contact ? Brushes.Red : touched ? Brushes.LimeGreen : new SolidColorBrush(Color.FromRgb(0xD0, 0xD0, 0xD0));
            txtTouch.Visibility = touched ? Visibility.Hidden : Visibility.Visible;
            txtRelease.Visibility = contact ? Visibility.Visible : Visibility.Hidden;
            txtReady.Visibility = btnOk.IsEnabled ? Visibility.Visible : Visibility.Hidden;
        }

        private void btnOk_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
        }
    }
}
