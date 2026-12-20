using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace StalkerModLauncher.Infrastructure;

public static class PopupGlassBackdropBehavior
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(PopupGlassBackdropBehavior),
        new PropertyMetadata(false, OnIsEnabledChanged));

    public static readonly DependencyProperty BlurRadiusProperty = DependencyProperty.RegisterAttached(
        "BlurRadius",
        typeof(double),
        typeof(PopupGlassBackdropBehavior),
        new PropertyMetadata(14d, OnVisualParameterChanged));

    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.RegisterAttached(
        "CornerRadius",
        typeof(CornerRadius),
        typeof(PopupGlassBackdropBehavior),
        new PropertyMetadata(default(CornerRadius), OnVisualParameterChanged));

    private static readonly ConditionalWeakTable<Panel, PopupBackdropAttachment> Attachments = new();

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    public static double GetBlurRadius(DependencyObject obj) => (double)obj.GetValue(BlurRadiusProperty);

    public static void SetBlurRadius(DependencyObject obj, double value) => obj.SetValue(BlurRadiusProperty, value);

    public static CornerRadius GetCornerRadius(DependencyObject obj) => (CornerRadius)obj.GetValue(CornerRadiusProperty);

    public static void SetCornerRadius(DependencyObject obj, CornerRadius value) => obj.SetValue(CornerRadiusProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Panel host)
        {
            return;
        }

        if (Attachments.TryGetValue(host, out var existing))
        {
            existing.Detach();
            Attachments.Remove(host);
        }

        if (e.NewValue is true)
        {
            var attachment = new PopupBackdropAttachment(host);
            Attachments.Add(host, attachment);
            attachment.Attach();
        }
    }

    private static void OnVisualParameterChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Panel host && Attachments.TryGetValue(host, out var attachment))
        {
            attachment.UpdateParameters();
        }
    }

    private sealed class PopupBackdropAttachment
    {
        private const int WmMove = 0x0003;
        private const int WmShowWindow = 0x0018;
        private const int WmWindowPosChanged = 0x0047;

        private readonly Panel _host;
        private readonly Border _blurLayer;
        private readonly VisualBrush _brush;
        private readonly BlurEffect _blurEffect;
        private ContextMenu? _contextMenu;
        private HwndSource? _hwndSource;
        private FrameworkElement? _source;
        private Rect _lastViewbox = Rect.Empty;
        private Size _lastClipSize = Size.Empty;
        private CornerRadius _lastCornerRadius = new(-1);
        private bool _attached;
        private bool _layoutUpdatedSubscribed;
        private bool _refreshScheduled;

        public PopupBackdropAttachment(Panel host)
        {
            _host = host;
            _brush = new VisualBrush
            {
                Stretch = Stretch.Fill,
                TileMode = TileMode.None,
                ViewboxUnits = BrushMappingMode.Absolute,
                ViewportUnits = BrushMappingMode.RelativeToBoundingBox,
                Viewport = new Rect(0, 0, 1, 1)
            };
            _blurEffect = new BlurEffect
            {
                KernelType = KernelType.Gaussian,
                RenderingBias = RenderingBias.Performance
            };
            _blurLayer = new Border
            {
                Background = _brush,
                Effect = _blurEffect,
                IsHitTestVisible = false,
                SnapsToDevicePixels = false
            };
            Panel.SetZIndex(_blurLayer, -100);
        }

        public void Attach()
        {
            if (_attached)
            {
                return;
            }

            _attached = true;
            UpdateParameters();
            if (!_host.Children.Contains(_blurLayer))
            {
                _host.Children.Insert(0, _blurLayer);
            }

            _host.Loaded += Host_OnLoaded;
            _host.Unloaded += Host_OnUnloaded;
            _host.SizeChanged += Host_OnSizeChanged;
            PresentationSource.AddSourceChangedHandler(_host, Host_OnSourceChanged);

            BindContextMenu();
            AttachHwndHook();
            if (_host.IsLoaded || _hwndSource is not null)
            {
                SubscribeLayoutUpdated();
                RefreshAll();
                ScheduleDeferredRefresh();
            }
        }

        public void Detach()
        {
            if (!_attached)
            {
                return;
            }

            _attached = false;
            _refreshScheduled = false;
            UnsubscribeLayoutUpdated();
            DetachHwndHook();
            UnbindContextMenu();
            PresentationSource.RemoveSourceChangedHandler(_host, Host_OnSourceChanged);
            _host.Loaded -= Host_OnLoaded;
            _host.Unloaded -= Host_OnUnloaded;
            _host.SizeChanged -= Host_OnSizeChanged;
            _host.Children.Remove(_blurLayer);
            ClearBackdrop();
        }

        public void UpdateParameters()
        {
            var blurRadius = Math.Max(0d, GetBlurRadius(_host));
            var pad = Math.Ceiling(blurRadius);
            _blurEffect.Radius = blurRadius;
            _blurLayer.Margin = new Thickness(-pad);
            _lastViewbox = Rect.Empty;
            _lastCornerRadius = new CornerRadius(-1);
            UpdateClip();
            UpdateViewbox();
        }

        private void Host_OnLoaded(object sender, RoutedEventArgs e)
        {
            SubscribeLayoutUpdated();
            BindContextMenu();
            AttachHwndHook();
            _source = null;
            _lastViewbox = Rect.Empty;
            RefreshAll();
            ScheduleDeferredRefresh();
        }

        private void Host_OnUnloaded(object sender, RoutedEventArgs e)
        {
            UnsubscribeLayoutUpdated();
            DetachHwndHook();
            UnbindContextMenu();
            ClearBackdrop();
        }

        private void Host_OnSourceChanged(object sender, SourceChangedEventArgs e)
        {
            if (e.NewSource is null)
            {
                UnsubscribeLayoutUpdated();
                DetachHwndHook();
                ClearBackdrop();
                return;
            }

            SubscribeLayoutUpdated();
            BindContextMenu();
            AttachHwndHook();
            _source = null;
            _lastViewbox = Rect.Empty;
            RefreshAll();
            ScheduleDeferredRefresh();
        }

        private void Host_OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateClip();
            UpdateViewbox();
            ScheduleDeferredRefresh();
        }

        private void Host_OnLayoutUpdated(object? sender, EventArgs e)
        {
            if (!_host.IsVisible)
            {
                return;
            }

            UpdateClip();
            UpdateViewbox();
        }

        private void ContextMenu_OnOpened(object sender, RoutedEventArgs e)
        {
            SubscribeLayoutUpdated();
            AttachHwndHook();
            _source = null;
            _lastViewbox = Rect.Empty;
            RefreshAll();
            ScheduleDeferredRefresh();
        }

        private void ContextMenu_OnClosed(object sender, RoutedEventArgs e)
        {
            UnsubscribeLayoutUpdated();
            DetachHwndHook();
            ClearBackdrop();
        }

        private void SubscribeLayoutUpdated()
        {
            if (!_attached || _layoutUpdatedSubscribed)
            {
                return;
            }

            _layoutUpdatedSubscribed = true;
            _host.LayoutUpdated += Host_OnLayoutUpdated;
        }

        private void UnsubscribeLayoutUpdated()
        {
            if (!_layoutUpdatedSubscribed)
            {
                return;
            }

            _layoutUpdatedSubscribed = false;
            _host.LayoutUpdated -= Host_OnLayoutUpdated;
        }

        private void AttachHwndHook()
        {
            var current = PresentationSource.FromVisual(_host) as HwndSource;
            if (ReferenceEquals(current, _hwndSource))
            {
                return;
            }

            DetachHwndHook();
            _hwndSource = current;
            _hwndSource?.AddHook(WndProc);
        }

        private void DetachHwndHook()
        {
            if (_hwndSource is not null)
            {
                _hwndSource.RemoveHook(WndProc);
                _hwndSource = null;
            }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (_attached &&
                (msg == WmWindowPosChanged || msg == WmMove || (msg == WmShowWindow && wParam != IntPtr.Zero)))
            {
                _lastViewbox = Rect.Empty;
                RefreshAll();
                ScheduleDeferredRefresh();
            }

            return IntPtr.Zero;
        }

        private void ScheduleDeferredRefresh()
        {
            if (!_attached || _refreshScheduled)
            {
                return;
            }

            _refreshScheduled = true;
            _host.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                _refreshScheduled = false;
                if (!_attached || !_host.IsVisible)
                {
                    return;
                }

                BindContextMenu();
                AttachHwndHook();
                _lastViewbox = Rect.Empty;
                RefreshAll();
                _blurLayer.InvalidateVisual();
            });
        }

        private void BindContextMenu()
        {
            var found = FindContextMenu(_host);
            if (ReferenceEquals(found, _contextMenu))
            {
                return;
            }

            UnbindContextMenu();
            _contextMenu = found;
            if (_contextMenu is not null)
            {
                _contextMenu.Opened += ContextMenu_OnOpened;
                _contextMenu.Closed += ContextMenu_OnClosed;
            }
        }

        private void UnbindContextMenu()
        {
            if (_contextMenu is not null)
            {
                _contextMenu.Opened -= ContextMenu_OnOpened;
                _contextMenu.Closed -= ContextMenu_OnClosed;
                _contextMenu = null;
            }
        }

        private void RefreshAll()
        {
            UpdateClip();
            UpdateViewbox();
        }

        private void ClearBackdrop()
        {
            _brush.Visual = null;
            _source = null;
            _lastViewbox = Rect.Empty;
        }

        private void UpdateClip()
        {
            var width = _host.ActualWidth;
            var height = _host.ActualHeight;
            var radius = GetCornerRadius(_host);
            if (width <= 0 || height <= 0)
            {
                return;
            }

            if (Math.Abs(width - _lastClipSize.Width) < 0.25 &&
                Math.Abs(height - _lastClipSize.Height) < 0.25 &&
                radius == _lastCornerRadius)
            {
                return;
            }

            _lastClipSize = new Size(width, height);
            _lastCornerRadius = radius;
            var r = Math.Clamp(
                Math.Max(Math.Max(radius.TopLeft, radius.TopRight), Math.Max(radius.BottomRight, radius.BottomLeft)),
                0d,
                Math.Min(width, height) / 2d);
            var clip = new RectangleGeometry(new Rect(0, 0, width, height), r, r);
            clip.Freeze();
            _host.Clip = clip;
        }

        private void UpdateViewbox()
        {
            var width = _host.ActualWidth;
            var height = _host.ActualHeight;
            if (width <= 0 || height <= 0)
            {
                return;
            }

            if (_contextMenu is null)
            {
                BindContextMenu();
            }

            _source ??= ResolveBackdropSource(_contextMenu);
            if (_source is null || _source.ActualWidth <= 0 || _source.ActualHeight <= 0)
            {
                _brush.Visual = null;
                return;
            }

            if (PresentationSource.FromVisual(_host) is null ||
                PresentationSource.FromVisual(_source) is null)
            {
                _brush.Visual = null;
                return;
            }

            var pad = Math.Ceiling(Math.Max(0d, _blurEffect.Radius));
            Rect viewbox;
            try
            {
                var screenTopLeft = _host.PointToScreen(new Point(-pad, -pad));
                var screenBottomRight = _host.PointToScreen(new Point(width + pad, height + pad));
                var sourceTopLeft = _source.PointFromScreen(screenTopLeft);
                var sourceBottomRight = _source.PointFromScreen(screenBottomRight);
                viewbox = new Rect(sourceTopLeft, sourceBottomRight);
            }
            catch (InvalidOperationException)
            {
                _brush.Visual = null;
                return;
            }

            if (viewbox.IsEmpty ||
                viewbox.Width <= 0 ||
                viewbox.Height <= 0 ||
                double.IsNaN(viewbox.X) ||
                double.IsNaN(viewbox.Y) ||
                double.IsInfinity(viewbox.Width) ||
                double.IsInfinity(viewbox.Height))
            {
                _brush.Visual = null;
                return;
            }

            var changed = false;
            if (!ReferenceEquals(_brush.Visual, _source))
            {
                _brush.Visual = _source;
                changed = true;
            }

            if (_lastViewbox.IsEmpty ||
                Math.Abs(viewbox.X - _lastViewbox.X) >= 0.25 ||
                Math.Abs(viewbox.Y - _lastViewbox.Y) >= 0.25 ||
                Math.Abs(viewbox.Width - _lastViewbox.Width) >= 0.25 ||
                Math.Abs(viewbox.Height - _lastViewbox.Height) >= 0.25)
            {
                _lastViewbox = viewbox;
                _brush.Viewbox = viewbox;
                changed = true;
            }

            if (changed)
            {
                _blurLayer.InvalidateVisual();
            }
        }

        private static ContextMenu? FindContextMenu(FrameworkElement host)
        {
            if (host.TemplatedParent is ContextMenu direct)
            {
                return direct;
            }

            DependencyObject? current = host;
            while (current is not null)
            {
                if (current is ContextMenu menu)
                {
                    return menu;
                }

                current = VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current);
            }

            return null;
        }

        private static FrameworkElement? ResolveBackdropSource(ContextMenu? contextMenu)
        {
            var target = contextMenu?.PlacementTarget;
            if (target is null)
            {
                return null;
            }

            var window = Window.GetWindow(target);
            return window?.Content as FrameworkElement;
        }
    }
}
