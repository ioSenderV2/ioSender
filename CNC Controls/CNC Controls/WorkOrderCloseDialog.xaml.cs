/*
 * WorkOrderCloseDialog.xaml.cs - part of CNC Controls library
 *
 * What the X beside a work order's name asks, and what leaving the tab or ioSender with unsaved changes
 * asks: save, don't save, or stay. The file name is right there to change, so this is also how a work order is saved as
 * a copy under another name.
 */

using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace CNC.Controls
{
    public enum WorkOrderLeaving { Closing, Tab, App }

    public partial class WorkOrderCloseDialog : Window
    {
        private const string Extension = ".workorder";
        private readonly string folder, openFile;

        // Where to save it; null = close without saving. Only meaningful when ShowDialog returned true.
        public string SaveAs { get; private set; }

        public WorkOrderCloseDialog(string folder, string openFile, string suggestedName, WorkOrderLeaving leaving)
        {
            this.folder = folder;
            this.openFile = openFile;
            InitializeComponent();
            DialogScaling.Apply(this);
            if (leaving != WorkOrderLeaving.Closing)
            {
                Title = leaving == WorkOrderLeaving.App ? "ioSender" : "Work Order";
                txtCloseQuestion.Visibility = Visibility.Collapsed;
                (leaving == WorkOrderLeaving.App ? txtExitQuestion : txtTabQuestion).Visibility = Visibility.Visible;
            }
            txtFileName.Text = suggestedName;
            UpdateNote();
            // Not the name box: on a tablet that would bring up the keyboard for the usual case, a plain Save.
            Loaded += (s, e) => btnSave.Focus();
        }

        private string TypedName
        {
            get
            {
                string name = txtFileName.Text.Trim();
                return name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - Extension.Length).Trim() : name;
            }
        }

        private bool IsOpenFile(string path)
        {
            return openFile != null && string.Equals(Path.GetFullPath(path), Path.GetFullPath(openFile), StringComparison.OrdinalIgnoreCase);
        }

        private void UpdateNote()
        {
            string name = TypedName;
            bool valid = name.Length > 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
            btnSave.IsEnabled = valid;
            if (!valid)
            {
                txtNote.Text = name.Length == 0 ? "Type a name to save it." : "A file name can't contain any of these: \\ / : * ? \" < > |";
                return;
            }
            string path = Path.Combine(folder, name + Extension);
            txtNote.Text = IsOpenFile(path) ? "Change the name to save a copy and leave this file as it was last saved."
                         : File.Exists(path) ? "There is already a work order with this name."
                         : openFile != null ? string.Format("Saves a copy. {0} stays as it was last saved.", Path.GetFileNameWithoutExtension(openFile))
                         : "Saves it in " + folder + ".";
        }

        private void txtFileName_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (txtNote != null && btnSave != null)
                UpdateNote();
        }

        private void btnSave_Click(object sender, RoutedEventArgs e)
        {
            string path = Path.Combine(folder, TypedName + Extension);
            if (!IsOpenFile(path) && File.Exists(path) &&
                AppDialogs.Show(string.Format("Replace the work order {0}?", TypedName), "Work order", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                                MessageBoxResult.No, "ReplaceWorkOrder", "Replace", "Keep it") != MessageBoxResult.Yes)
                return;
            SaveAs = path;
            DialogResult = true;
        }

        private void btnDontSave_Click(object sender, RoutedEventArgs e)
        {
            SaveAs = null;
            DialogResult = true;
        }
    }
}
