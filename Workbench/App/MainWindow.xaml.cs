using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Workbench.App;

public partial class MainWindow : Window
{
    readonly CancellationTokenSource _closing = new();

    public MainWindow()
    {
        InitializeComponent();
        var vm = new MainViewModel();
        DataContext = vm;
        Loaded += async (_, _) => await vm.RunAsync(_closing.Token);
        Closed += (_, _) => _closing.Cancel();
        // A newly selected session opens fitted to the width; later updates keep the user's zoom.
        SessionVm? fitted = null;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.Zoom)) AnimateZoom(vm.Zoom);
            if (e.PropertyName != nameof(MainViewModel.Tree) || vm.SelectedSession == fitted) return;
            fitted = vm.SelectedSession;
            Fit();
        };
    }

    void OnFitClick(object sender, RoutedEventArgs e) => Fit();

    void Fit()
    {
        var vm = (MainViewModel)DataContext;
        if (vm.Tree.Width <= 0 || TreeScroll.ViewportWidth <= 0) return;
        vm.Zoom = Math.Clamp((TreeScroll.ViewportWidth - 48) / vm.Tree.Width, 0.25, 1); // 48: the tree's margin
    }

    void OnZoomIn(object sender, RoutedEventArgs e) => ((MainViewModel)DataContext).ZoomBy(1.2);
    void OnZoomOut(object sender, RoutedEventArgs e) => ((MainViewModel)DataContext).ZoomBy(1 / 1.2);

    void OnTreeWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        ((MainViewModel)DataContext).ZoomBy(e.Delta > 0 ? 1.1 : 1 / 1.1);
        e.Handled = true;
    }

    // Glide to the new zoom; jump when Windows animations are off.
    void AnimateZoom(double zoom)
    {
        foreach (var p in new[] { ScaleTransform.ScaleXProperty, ScaleTransform.ScaleYProperty })
            TreeScale.BeginAnimation(p, SystemParameters.ClientAreaAnimation
                ? new DoubleAnimation(zoom, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } }
                : new DoubleAnimation(zoom, TimeSpan.Zero));
    }

    void OnNodeClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is RunNode node) ((MainViewModel)DataContext).Select(node);
    }

    void OnClearFilters(object sender, RoutedEventArgs e) => ((MainViewModel)DataContext).ClearFilters();

    void OnRemoveFilter(object sender, RoutedEventArgs e) => ((FilterOption)((FrameworkElement)sender).DataContext).IsChecked = false;

    // Dark title bar to match the window (Windows 11; older builds ignore the attribute).
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        int on = 1;
        DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref on, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
