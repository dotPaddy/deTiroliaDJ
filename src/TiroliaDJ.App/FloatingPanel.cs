using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using TiroliaDJ.Core;

namespace TiroliaDJ.App;

/// <summary>
/// A window-like panel inside the workspace canvas: drag it by the title bar, resize with the corner
/// grip, close with the ✕ button. Position and size live in Canvas.Left/Top and Width/Height.
/// </summary>
public class FloatingPanel : ContentControl
{
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<FloatingPanel, string?>(nameof(Title));

    public string? Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string PanelId { get; set; } = "";

    /// <summary>The user closed the panel with its ✕ button.</summary>
    public event Action<FloatingPanel>? CloseRequested;
    /// <summary>The panel was clicked and should come to the front.</summary>
    public event Action<FloatingPanel>? Activated;

    private bool _moving, _dragging, _resizing;   // _dragging: the mouse really moved, not just a click
    private Point _pressPoint;
    private double _startLeft, _startTop, _startW, _startH;
    private List<PanelBox> _others = new();

    private static double Coord(double v) => double.IsNaN(v) ? 0 : v;

    /// <summary>The other visible panels in the same workspace, as they are when a move or resize begins.</summary>
    private List<PanelBox> OtherPanels() =>
        (Parent as Panel)?.Children.OfType<FloatingPanel>()
            .Where(p => !ReferenceEquals(p, this) && p.IsVisible)
            .Select(p => new PanelBox(Coord(Canvas.GetLeft(p)), Coord(Canvas.GetTop(p)), p.Bounds.Width, p.Bounds.Height))
            .ToList() ?? new List<PanelBox>();

    public FloatingPanel()
    {
        MinWidth = WorkspaceLayout.MinWidth;
        MinHeight = WorkspaceLayout.MinHeight;
        AddHandler(PointerPressedEvent, (_, _) => Activated?.Invoke(this), RoutingStrategies.Tunnel);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        if (e.NameScope.Find<Control>("PART_Title") is { } title)
        {
            title.PointerPressed += (_, ev) =>
            {
                if (!ev.GetCurrentPoint(title).Properties.IsLeftButtonPressed) return;
                if ((ev.Source as Visual)?.FindAncestorOfType<Button>(true) != null) return; // ✕ handles itself
                if (Parent is not Visual host) return;
                _moving = true; _dragging = false;
                _pressPoint = ev.GetPosition(host);
                _startLeft = Coord(Canvas.GetLeft(this)); _startTop = Coord(Canvas.GetTop(this));
                _others = OtherPanels();
                ev.Pointer.Capture(title);
                ev.Handled = true;
            };
            title.PointerMoved += (_, ev) =>
            {
                if (!_moving || Parent is not Visual host) return;
                var p = ev.GetPosition(host);
                var hb = host.Bounds;
                // a click (to bring the panel to the front) with a slightly shaky hand must not move it
                if (!_dragging && Math.Abs(p.X - _pressPoint.X) + Math.Abs(p.Y - _pressPoint.Y) < PanelGeometry.MoveThreshold) return;
                _dragging = true;
                // keep at least part of the title bar reachable inside the workspace
                double x = _startLeft + p.X - _pressPoint.X, y = _startTop + p.Y - _pressPoint.Y;
                // line up with the edges and neighbours when close, so panels end up neatly side by side
                (x, y) = PanelGeometry.Snap(x, y, Bounds.Width, Bounds.Height, _others, hb.Width, hb.Height);
                x = Math.Clamp(x, 60 - Bounds.Width, Math.Max(0, hb.Width - 60));
                y = Math.Clamp(y, 0, Math.Max(0, hb.Height - 26));
                Canvas.SetLeft(this, x); Canvas.SetTop(this, y);
            };
            title.PointerReleased += (_, ev) => { _moving = false; ev.Pointer.Capture(null); };
            title.PointerCaptureLost += (_, _) => _moving = false;
        }

        if (e.NameScope.Find<Button>("PART_Close") is { } close)
            close.Click += (_, _) => CloseRequested?.Invoke(this);

        if (e.NameScope.Find<Control>("PART_Grip") is { } grip)
        {
            grip.PointerPressed += (_, ev) =>
            {
                if (!ev.GetCurrentPoint(grip).Properties.IsLeftButtonPressed || Parent is not Visual host) return;
                _resizing = true;
                _pressPoint = ev.GetPosition(host);
                _startW = Bounds.Width; _startH = Bounds.Height;
                _startLeft = Coord(Canvas.GetLeft(this)); _startTop = Coord(Canvas.GetTop(this));
                _others = OtherPanels();
                ev.Pointer.Capture(grip);
                ev.Handled = true;
            };
            grip.PointerMoved += (_, ev) =>
            {
                if (!_resizing || Parent is not Visual host) return;
                var p = ev.GetPosition(host);
                // grow up to the neighbours and the workspace edge, never over them
                var (w, h) = PanelGeometry.Resize(new PanelBox(_startLeft, _startTop, _startW, _startH),
                    _startW + p.X - _pressPoint.X, _startH + p.Y - _pressPoint.Y, _others,
                    host.Bounds.Width, host.Bounds.Height, MinWidth, MinHeight);
                Width = w; Height = h;
            };
            grip.PointerReleased += (_, ev) => { _resizing = false; ev.Pointer.Capture(null); };
            grip.PointerCaptureLost += (_, _) => _resizing = false;
        }
    }
}
