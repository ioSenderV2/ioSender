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
using System.Linq;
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

            public string BuildText { get { return Release.DriverSha; } }
            public string DateText { get { return Release.Created.HasValue ? Release.Created.Value.ToString("MMM d, yyyy h:mm tt", CultureInfo.InvariantCulture) : "Unknown"; } }
            public string FromText { get { return Release.LocalFile ? "This computer" : Release.Prerelease ? "GitHub pre-release" : "GitHub"; } }
        }

        public delegate List<Build> FetchBuilds(out string error);

        private readonly ObservableCollection<Build> builds;

        public Build Selected { get; private set; }

        /// <param name="board">The controller, as it names itself.</param>
        /// <param name="running">The build on the board now.</param>
        /// <param name="kept">The builds kept on this computer.</param>
        /// <param name="fetch">Gets the published ones. Run on a background thread; the list is usable meanwhile.</param>
        public FirmwareRollbackDialog(string board, string running, IEnumerable<Build> kept, FetchBuilds fetch)
        {
            InitializeComponent();
            DialogScaling.Apply(this);

            if (!string.IsNullOrEmpty(board))
                Title = "Available firmware for the " + board + " controller";
            txtRunning.Text = "You have: " + running;
            txtGitHub.Text = "Looking on GitHub...";
            dgrBuilds.ItemsSource = builds = new ObservableCollection<Build>(kept);
            dgrBuilds.SelectedIndex = 0;

            Loaded += (s, e) => ThreadPool.QueueUserWorkItem(_ =>
            {
                string error;
                var published = fetch(out error);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    // Images from before the stamp carried the date only have the build computer's clock: the
                    // same build must not show two dates.
                    foreach (var build in builds)
                        build.Release.Created = published.FirstOrDefault(p => p.Release.DriverRef == build.Release.DriverRef)?.Release.Created
                                                ?? build.Release.Created;
                    dgrBuilds.Items.Refresh();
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
