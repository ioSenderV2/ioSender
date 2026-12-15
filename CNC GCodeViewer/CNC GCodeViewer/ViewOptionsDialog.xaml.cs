/*
 * ViewOptionsDialog.xaml.cs - part of CNC GCodeViewer
 *
 * The 3D view's own options, reached from a button on the view itself.
 *
 * Binds straight to the live CarveViewConfig and applies as you toggle - there is no OK/Cancel, because the
 * result of every one of these is visible behind the dialog the moment it changes. Settings are saved on
 * close so a session's preference survives a restart.
 *
 * SINCE 2026-10-30 THIS IS A THIN WINDOW. The options themselves live in CarveViewOptionsControl, which
 * Settings > User Interface > 3D View hosts as well - one definition, two entrances, so the page and this
 * dialog cannot come to disagree about what the 3D view's settings are. Reset view lived in here from
 * 2026-10-30 to 2026-12-14 and is now a button on the view's own strip, next to View options - resetting
 * turned out to be the thing you reach for exactly when the view is unusable, which is the worst moment
 * to have it behind a dialog. The DataContext set below flows down to the shared control.
 */

using System.Windows;

namespace CNC.Controls.Viewer
{
    public partial class ViewOptionsDialog : Window
    {
        public ViewOptionsDialog(CarveViewConfig config)
        {
            InitializeComponent();

            DataContext = config;
        }

        private void btnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        /// <summary>
        /// Persist on close rather than in the Close button's handler: Escape and the title-bar X close the
        /// window without going near that button, and a preference that survives only the polite exit is
        /// the kind of thing nobody notices until they have set it three times.
        /// </summary>
        protected override void OnClosed(System.EventArgs e)
        {
            base.OnClosed(e);
            AppConfig.Settings.Save();
        }
    }
}
