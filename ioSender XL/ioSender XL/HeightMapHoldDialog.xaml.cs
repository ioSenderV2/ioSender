/*
 * HeightMapHoldDialog.xaml.cs - part of ioSender XL
 *
 * The Continue / Cancel pop-up shown while a height map waits for the touch plate to be moved. NOT modal: the
 * probing engine pumps the UI itself while it waits, and the hold can also be ended by Cycle Start or the
 * shutter remote, so the view opens and closes this from the engine's state rather than waiting on it.
 */

using System;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using CNC.Controls;

namespace GCode_Sender
{
    public partial class HeightMapHoldDialog : Window
    {
        private readonly Action onContinue, onCancel;
        private bool answered;

        public HeightMapHoldDialog(int point, int total, Action onContinue, Action onCancel)
        {
            InitializeComponent();
            DialogScaling.Apply(this);
            this.onContinue = onContinue;
            this.onCancel = onCancel;
            txtPoint.Text = string.Format(CultureInfo.CurrentCulture, "Point {0} of {1}", point, total);
        }

        /// <summary>Close because the hold ended some other way - answers nothing.</summary>
        public void Dismiss()
        {
            if (answered)
                return;
            answered = true;
            Close();
        }

        private void Answer(Action action)
        {
            if (answered)
                return;
            answered = true;    // first: the action can end the hold, which calls Dismiss
            Close();
            action();
        }

        private void btnContinue_Click(object sender, RoutedEventArgs e)
        {
            Answer(onContinue);
        }

        private void btnCancel_Click(object sender, RoutedEventArgs e)
        {
            Answer(onCancel);
        }

        // The window's own X. The run is still waiting, so it has to mean something: Cancel, which keeps the
        // points already taken for Retry.
        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (!answered)
            {
                answered = true;
                Dispatcher.BeginInvoke(onCancel);
            }
        }
    }
}
