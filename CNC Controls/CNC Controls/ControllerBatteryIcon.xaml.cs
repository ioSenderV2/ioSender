using System.Windows.Controls;

namespace CNC.Controls
{
    /// <summary>Small battery icon for the Xbox controller. Set DataContext to <see cref="GamepadInput.Battery"/>.</summary>
    public partial class ControllerBatteryIcon : UserControl
    {
        public ControllerBatteryIcon()
        {
            InitializeComponent();
        }
    }
}
