/*
 * FirmwareRollbackDialog.xaml.cs - part of CNC Controls library
 *
 * Pick one of the builds FirmwareArchive has kept. Picks only; the caller confirms and flashes.
 */

using System.Collections.Generic;
using System.Windows;

namespace CNC.Controls
{
    public partial class FirmwareRollbackDialog : Window
    {
        public FirmwareArchive.Entry Selected { get; private set; }

        public FirmwareRollbackDialog(string running, List<FirmwareArchive.Entry> builds)
        {
            InitializeComponent();
            DialogScaling.Apply(this);

            txtRunning.Text = "Running now: " + running;
            dgrBuilds.ItemsSource = builds;
            dgrBuilds.SelectedIndex = 0;
        }

        private void RollBack_Click(object sender, RoutedEventArgs e)
        {
            Selected = dgrBuilds.SelectedItem as FirmwareArchive.Entry;
            if (Selected != null)
                DialogResult = true;
        }
    }
}
