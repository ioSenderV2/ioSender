/*
 * FirmwareRollbackDialog.xaml.cs - part of CNC Controls library
 *
 * Pick an earlier build: one FirmwareArchive has kept, or one published on GitHub. Picks only; the caller
 * confirms and flashes.
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace CNC.Controls
{
    public partial class FirmwareRollbackDialog : Window
    {
        public class Build
        {
            public FirmwareUpdateManager.ReleaseInfo Release;
            // The settings layout it expects, empty when not known - see FirmwareArchive.
            public string NvsVersion = string.Empty;
            public DateTime Date;

            public string BuildText { get { return Release.DriverRef; } }
            public string DateText { get { return Date.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture); } }
            public string FromText { get { return Release.LocalFile ? "This computer" : Release.Prerelease ? "GitHub pre-release" : "GitHub"; } }
        }

        public delegate List<Build> FetchBuilds(out string error);

        private readonly ObservableCollection<Build> builds;

        public Build Selected { get; private set; }

        /// <param name="running">The build on the board now.</param>
        /// <param name="kept">The builds kept on this computer.</param>
        /// <param name="fetch">Gets the published ones. Run on a background thread; the list is usable meanwhile.</param>
        public FirmwareRollbackDialog(string running, IEnumerable<Build> kept, FetchBuilds fetch)
        {
            InitializeComponent();
            DialogScaling.Apply(this);

            txtRunning.Text = "Running now: " + running;
            txtGitHub.Text = "Looking on GitHub...";
            dgrBuilds.ItemsSource = builds = new ObservableCollection<Build>(kept);
            dgrBuilds.SelectedIndex = 0;

            Loaded += (s, e) => ThreadPool.QueueUserWorkItem(_ =>
            {
                string error;
                var published = fetch(out error);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    foreach (var build in published)
                        builds.Add(build);
                    if (dgrBuilds.SelectedItem == null)
                        dgrBuilds.SelectedIndex = 0;
                    txtGitHub.Text = error != null ? "GitHub: " + error : builds.Count == 0 ? "No earlier builds found." : " ";
                }));
            });
        }

        private void Builds_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            btnRollBack.IsEnabled = dgrBuilds.SelectedItem != null;
        }

        private void RollBack_Click(object sender, RoutedEventArgs e)
        {
            Selected = dgrBuilds.SelectedItem as Build;
            if (Selected != null)
                DialogResult = true;
        }
    }
}
