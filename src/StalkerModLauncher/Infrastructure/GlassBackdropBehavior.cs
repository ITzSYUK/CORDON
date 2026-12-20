using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace StalkerModLauncher.Infrastructure;

public static class GlassBackdropBehavior
{
    public static readonly DependencyProperty SourceNameProperty = DependencyProperty.RegisterAttached(
        "SourceName",
        typeof(string),
        typeof(GlassBackdropBehavior),
        new PropertyMetadata(null, OnSourceNameChanged));

    public static readonly DependencyProperty BlurRadiusProperty = DependencyProperty.RegisterAttached(
        "BlurRadius",
        typeof(double),
        typeof(GlassBackdropBehavior),
        new PropertyMetadata(14d, OnVisualParameterChanged));

    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.RegisterAttached(
        "CornerRadius",
        typeof(CornerRadius),
        typeof(GlassBackdropBehavior),
        new PropertyMetadata(default(CornerRadius), OnVisualParameterChanged));

    private static readonly ConditionalWeakTable<Panel, BackdropAttachment> Attachments = new();

    public static string? GetSourceName(DependencyObject obj) => (string?)obj.GetValue(SourceNameProperty);

    public static void SetSourceName(DependencyObject obj, string? value) => obj.SetValue(SourceNameProperty, value);

    public static double GetBlurRadius(DependencyObject obj) => (double)obj.GetValue(BlurRadiusProperty);

    public static void SetBlurRadius(DependencyObject obj, double value) => obj.SetValue(BlurRadiusProperty, value);

    public static CornerRadius GetCornerRadius(DependencyObject obj) => (CornerRadius)obj.GetValue(CornerRadiusProperty);

    public static void SetCornerRadius(DependencyObject obj, CornerRadius value) => obj.SetValue(CornerRadiusProperty, value);

    private static void OnSourceNameChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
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

        if (e.NewValue is string sourceName && !string.IsNullOrWhiteSpace(sourceName))
        {
            var attachment = new BackdropAttachment(host, sourceName);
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

    private sealed class BackdropAttachment
    {
        private readonly Panel _host;
        private readonly string _sourceName;
        private readonly Border _blurLayer;
        private readonly VisualBrush _brush;
        private readonly BlurEffect _blurEffect;
        private FrameworkElement? _source;
        private Rect _lastViewbox = Rect.Empty;
        private Size _lastClipSize = Size.Empty;
        private CornerRadius _lastCornerRadius = new(-1);
        private bool _attached;
        private bool _layoutUpdatedSubscribed;

        public BackdropAttachment(Panel host, string sourceName)
        {
            _host = host;
            _sourceName = sourceName;
            _brush = new VisualBrush
            {
                Stretch = Stretch.Fill,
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

            if (_host.IsLoaded)
            {
                SubscribeLayoutUpdated();
                RefreshAll();
            }
        }

        public void Detach()
        {
            if (!_attached)
            {
                return;
            }

            _attached = false;
            UnsubscribeLayoutUpdated();
            _host.Loaded -= Host_OnLoaded;
            _host.Unloaded -= Host_OnUnloaded;
            _host.SizeChanged -= Host_OnSizeChanged;
            _host.Children.Remove(_blurLayer);
            _brush.Visual = null;
            _source = null;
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
            _source = null;
            _lastViewbox = Rect.Empty;
            RefreshAll();
        }

        private void Host_OnUnloaded(object sender, RoutedEventArgs e)
        {
            UnsubscribeLayoutUpdated();
            _brush.Visual = null;
            _source = null;
            _lastViewbox = Rect.Empty;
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

        private void Host_OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateClip();
            UpdateViewbox();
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

        private void RefreshAll()
        {
            UpdateClip();
            UpdateViewbox();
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
            _host.Clip = CreateRoundedClipGeometry(width, height, radius);
        }

        private static Geometry CreateRoundedClipGeometry(double width, double height, CornerRadius radius)
        {
            var tl = Math.Clamp(radius.TopLeft, 0d, Math.Min(width, height) / 2d);
            var tr = Math.Clamp(radius.TopRight, 0d, Math.Min(width, height) / 2d);
            var br = Math.Clamp(radius.BottomRight, 0d, Math.Min(width, height) / 2d);
            var bl = Math.Clamp(radius.BottomLeft, 0d, Math.Min(width, height) / 2d);

            if (Math.Abs(tl - tr) < 0.01 && Math.Abs(tr - br) < 0.01 && Math.Abs(br - bl) < 0.01)
            {
                var rect = new RectangleGeometry(new Rect(0, 0, width, height), tl, tl);
                rect.Freeze();
                return rect;
            }

            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(new Point(tl, 0), true, true);
                ctx.LineTo(new Point(width - tr, 0), true, false);
                if (tr > 0)
                {
                    ctx.ArcTo(new Point(width, tr), new Size(tr, tr), 0, false, SweepDirection.Clockwise, true, false);
                }

                ctx.LineTo(new Point(width, height - br), true, false);
                if (br > 0)
                {
                    ctx.ArcTo(new Point(width - br, height), new Size(br, br), 0, false, SweepDirection.Clockwise, true, false);
                }

                ctx.LineTo(new Point(bl, height), true, false);
                if (bl > 0)
                {
                    ctx.ArcTo(new Point(0, height - bl), new Size(bl, bl), 0, false, SweepDirection.Clockwise, true, false);
                }

                ctx.LineTo(new Point(0, tl), true, false);
                if (tl > 0)
                {
                    ctx.ArcTo(new Point(tl, 0), new Size(tl, tl), 0, false, SweepDirection.Clockwise, true, false);
                }
            }

            geometry.Freeze();
            return geometry;
        }

        private void UpdateViewbox()
        {
            var width = _host.ActualWidth;
            var height = _host.ActualHeight;
            if (width <= 0 || height <= 0)
            {
                return;
            }

            _source ??= FindBackdropSource(_host, _sourceName);
            if (_source is null || _source.ActualWidth <= 0 || _source.ActualHeight <= 0)
            {
                return;
            }

            if (!HaveCommonVisualRoot(_host, _source))
            {
                return;
            }

            var pad = Math.Ceiling(Math.Max(0d, _blurEffect.Radius));
            Point topLeft;
            try
            {
                topLeft = _host.TranslatePoint(new Point(-pad, -pad), _source);
            }
            catch (InvalidOperationException)
            {
                return;
            }

            var viewbox = new Rect(topLeft.X, topLeft.Y, width + (pad * 2), height + (pad * 2));
            if (!ReferenceEquals(_brush.Visual, _source))
            {
                _brush.Visual = _source;
            }

            if (!_lastViewbox.IsEmpty &&
                Math.Abs(viewbox.X - _lastViewbox.X) < 0.25 &&
                Math.Abs(viewbox.Y - _lastViewbox.Y) < 0.25 &&
                Math.Abs(viewbox.Width - _lastViewbox.Width) < 0.25 &&
                Math.Abs(viewbox.Height - _lastViewbox.Height) < 0.25)
            {
                return;
            }

            _lastViewbox = viewbox;
            _brush.Viewbox = viewbox;
        }

        private static FrameworkElement? FindBackdropSource(DependencyObject start, string sourceName)
        {
            var current = VisualTreeHelper.GetParent(start);
            while (current is not null)
            {
                if (current is FrameworkElement element && element.FindName(sourceName) is FrameworkElement found)
                {
                    return found;
                }

                current = VisualTreeHelper.GetParent(current);
            }

            return null;
        }

        private static bool HaveCommonVisualRoot(DependencyObject first, DependencyObject second) =>
            ReferenceEquals(GetVisualRoot(first), GetVisualRoot(second));

        private static DependencyObject GetVisualRoot(DependencyObject element)
        {
            var current = element;
            while (VisualTreeHelper.GetParent(current) is DependencyObject parent)
            {
                current = parent;
            }

            return current;
        }
    }
}
