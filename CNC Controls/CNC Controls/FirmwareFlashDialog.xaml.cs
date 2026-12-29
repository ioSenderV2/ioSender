/*
 * FirmwareFlashDialog.xaml.cs - part of CNC Controls library
 *
 * Stays up for the whole of a firmware flash: says what is happening, and enables Reconnect only once the
 * board answers again. It cannot be closed while the flash is running.
 */

using System;
using System.ComponentModel;
using System.Threading;
using System.Windows;

namespace CNC.Controls
{
    public partial class FirmwareFlashDialog : Window
    {
        public class Outcome
        {
            public string Text;
            // False when nothing was sent to the board (a failed download): the connection is still up.
            public bool Disconnected;
        }

        private readonly Func<Action<string>, Outcome> work;
        private bool running = true;

        /// <summary>The operator pressed Reconnect.</summary>
        public bool ReconnectRequested { get; private set; }

        /// <param name="work">The flash itself, run on a background thread. It is handed a callback for
        /// status lines and returns when the board is back, or when it has given up.</param>
        public FirmwareFlashDialog(Func<Action<string>, Outcome> work)
        {
            InitializeComponent();
            DialogScaling.Apply(this);

            this.work = work;
            Loaded += (s, e) => ThreadPool.QueueUserWorkItem(_ => Run());
        }

        private void Run()
        {
            Outcome outcome;
            try { outcome = work(SetStatus); }
            catch (Exception ex) { outcome = new Outcome { Text = "Flash failed: " + ex.Message, Disconnected = true }; }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                running = false;
                txtStatus.Text = outcome.Text;
                barBusy.Visibility = Visibility.Collapsed;
                btnClose.IsEnabled = true;
                btnReconnect.IsEnabled = outcome.Disconnected;
                (outcome.Disconnected ? btnReconnect : btnClose).Focus();
            }));
        }

        private void SetStatus(string text)
        {
            Dispatcher.BeginInvoke(new Action(() => txtStatus.Text = text));
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (running)
                e.Cancel = true;
            base.OnClosing(e);
        }

        private void Reconnect_Click(object sender, RoutedEventArgs e)
        {
            ReconnectRequested = true;
            Close();
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
