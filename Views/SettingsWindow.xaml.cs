using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Forms;

namespace CaptionScribe.Views
{
    public partial class SettingsWindow : Window
    {
        private const double WorkAreaMargin = 16;

        public SettingsWindow()
        {
            InitializeComponent();
            SourceInitialized += (_, _) => FitWorkArea(Owner ?? this);
            LocationChanged += (_, _) => FitWorkArea(this);
            DpiChanged += (_, _) => FitWorkArea(this);
        }

        private void FitWorkArea(Window window)
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;
            var area = Screen.FromHandle(handle).WorkingArea;
            var dpi = VisualTreeHelper.GetDpi(window);
            MaxHeight = Math.Max(1, area.Height / dpi.DpiScaleY - WorkAreaMargin);
            MaxWidth = Math.Max(1, area.Width / dpi.DpiScaleX - WorkAreaMargin);
        }
    }
}
