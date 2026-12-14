using System.Globalization;
using System.Numerics;
using Consysto.CadPreview.Drawing;
using Consysto.CadPreview.Annotations;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using VirtualKeyModifiers = Windows.System.VirtualKeyModifiers;

namespace Consysto.CadPreview.WinUI;

/// <summary>
/// Interactive 2D drawing: drag to pan, wheel to zoom around the cursor, double-click to fit. A toolbar measures the
/// overall size, distances, radii and angles in the units the file states; clicks pick points while a tool is on.
/// </summary>
/// <remarks>Built without XAML so the library ships no resources the host package would have to merge.</remarks>
public sealed partial class CadDrawingView : UserControl
{
    private const float FitMargin = 16f;
    private const float SnapDistance = 8f;
    private const float ClickSlop = 4f;

    private readonly CanvasControl _canvas = new();
    private readonly ToggleButton _boundsButton;
    private readonly ToggleButton[] _toolButtons;
    private readonly Button _clearButton;
    private readonly TextBlock _status = new() { IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap };
    private readonly Border _statusBar;
    private Drawing2D? _drawing;
    private DrawingPainter? _painter;
    private float _scale = 1f;
    private Vector2 _origin;
    private bool _fitPending = true;
    // Consysto fork: the quick-preview overlay grows the card open, and the canvas' first Draw can land mid-animation,
    // fitting to a width narrower than the settled one — the drawing then sits off-centre for good, because SizeChanged
    // only repaints. Re-fit on every size change until the person actually zooms or pans by hand.
    private bool _autoFit = true;
    private bool _dragging;
    private bool _pressMoved;
    private Vector2 _lastPointer;
    private Vector2 _pressPointer;

    private CadMeasureText _text = new();
    private MeasureTool _tool;
    private DrawingMeasure? _measure;
    private bool _measurePreparing;

    // Counts the drawings given to the view, so that preparation started for an earlier one is recognised and dropped.
    private int _measureGeneration;
    private readonly List<DrawingPick> _pending = [];
    private readonly List<Measurement> _measurements = [];
    private Measurement? _placementMeasurement;
    private DimensionAnnotationDocument? _annotationDocument;
    private DrawingPick? _hover;
    private string? _notice;

    public CadDrawingView()
    {
        // A transparent brush keeps the whole area hit-testable for panning and zooming.
        Background = new SolidColorBrush(Colors.Transparent);

        _boundsButton = CadMeshView.ToolbarToggle("⬚");
        _boundsButton.Click += (_, _) => UpdateOverlay();
        _toolButtons = [CadMeshView.ToolbarToggle("↔"), CadMeshView.ToolbarToggle("⌀"), CadMeshView.ToolbarToggle("∠")];
        for (int i = 0; i < _toolButtons.Length; i++)
        {
            var tool = (MeasureTool)(i + 1);
            _toolButtons[i].Click += (_, _) => SelectTool(_tool == tool ? MeasureTool.None : tool);
        }

        _clearButton = new Button { Content = "✕", Padding = new Thickness(8, 2, 8, 4), MinWidth = 32 };
        _clearButton.Click += (_, _) => ClearMeasurements();

        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            Margin = new Thickness(4),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        toolbar.Children.Add(_boundsButton);
        foreach (var button in _toolButtons)
            toolbar.Children.Add(button);
        toolbar.Children.Add(_clearButton);

        _statusBar = new Border
        {
            Child = _status,
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(4),
            CornerRadius = new CornerRadius(4),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = CadMeshView.ThemeBrush("AcrylicInAppFillColorDefaultBrush"),
            Visibility = Visibility.Collapsed,
        };

        var root = new Grid();
        root.Children.Add(_canvas);
        root.Children.Add(toolbar);
        root.Children.Add(_statusBar);
        Content = root;
        ApplyText();

        _canvas.Draw += OnDraw;
        _canvas.CreateResources += (_, _) => ResetPainter();
        _canvas.SizeChanged += (_, _) =>
        {
            if (_autoFit)
                _fitPending = true;
            _canvas.Invalidate();
        };

        PointerWheelChanged += OnPointerWheelChanged;
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerExited += (_, _) => SetHover(null);
        PointerCaptureLost += (_, _) => _dragging = false;
        DoubleTapped += (_, _) =>
        {
            // While measuring, a double-click is two picks, not a request to fit
            if (_tool == MeasureTool.None)
                Fit();
        };
        ActualThemeChanged += (_, _) => _canvas.Invalidate();

        // Win2D controls must be detached explicitly, otherwise the device and the control keep each other alive.
        Unloaded += (_, _) =>
        {
            ResetPainter();
            _canvas.RemoveFromVisualTree();
        };
    }

    private enum MeasureTool
    {
        None,
        Distance,
        Radius,
        Angle,
    }

    private enum MeasurementKind
    {
        Distance,
        Circle,
        Angle,
    }

    /// <param name="Points">Two ends of a distance; for an angle the vertex and the two picks.</param>
    /// <param name="Segments">For an angle: the two picked lines, end to end, drawn highlighted and extended to the vertex.</param>
    private sealed record Measurement(
        MeasurementKind Kind,
        Point2[] Points,
        DrawingCurve? Circle,
        string Label,
        string Detail,
        DrawingCurve[]? Holes = null,
        Point2[]? Segments = null,
        Point2? Placement = null);

    public Drawing2D? Drawing
    {
        get => _drawing;
        set
        {
            _drawing = value;
            ResetPainter();
            _autoFit = true;
            _fitPending = true;
            _measure = null;
            _measurePreparing = false;
            _measureGeneration++;
            _pending.Clear();
            _measurements.Clear();
            _placementMeasurement = null;
            _hover = null;
            _notice = null;
            if (_tool != MeasureTool.None)
                PrepareMeasure();
            UpdateOverlay();
        }
    }

    /// <summary>Saved dimensions supplied by the host. The viewer does not own file-system persistence.</summary>
    public DimensionAnnotationDocument? AnnotationDocument
    {
        get => _annotationDocument;
        set
        {
            _annotationDocument = value;
            _measurements.Clear();
            if (value is not null)
            {
                foreach (var dimension in value.Dimensions)
                {
                    if (dimension.Space != AnnotationSpace.Drawing2D || dimension.Kind != DimensionKind.Linear || dimension.AnchorPoints.Length < 2)
                        continue;
                    var a = new Point2(dimension.AnchorPoints[0][0], dimension.AnchorPoints[0][1]);
                    var b = new Point2(dimension.AnchorPoints[1][0], dimension.AnchorPoints[1][1]);
                    _measurements.Add(new Measurement(MeasurementKind.Distance, [a, b], null,
                        dimension.LabelOverride ?? Format(Distance(a, b) * UnitScale) + " " + UnitName,
                        dimension.LabelOverride ?? Format(Distance(a, b) * UnitScale) + " " + UnitName,
                        Placement: new Point2(dimension.Placement[0], dimension.Placement[1])));
                }
            }
            UpdateOverlay();
        }
    }

    public event Action<DimensionAnnotationDocument>? AnnotationsChanged;

    /// <summary>The words of the measuring tools, in the host's language.</summary>
    public CadMeasureText MeasureText
    {
        get => _text;
        set
        {
            _text = value ?? new CadMeasureText();
            ApplyText();
            UpdateOverlay();
        }
    }

    public void Fit()
    {
        _autoFit = true;
        _fitPending = true;
        _canvas.Invalidate();
    }

    internal static Color Ink(Rgb rgb, bool darkTheme)
    {
        double luminance = rgb.Luminance;
        if (darkTheme)
            return luminance < 0.25 ? Color.FromArgb(255, 0xE6, 0xE6, 0xE6) : Color.FromArgb(255, rgb.R, rgb.G, rgb.B);
        return luminance > 0.8 ? Color.FromArgb(255, 0x1F, 0x1F, 0x1F) : Color.FromArgb(255, rgb.R, rgb.G, rgb.B);
    }

    private void ApplyText()
    {
        ToolTipService.SetToolTip(_boundsButton, _text.BoundsTool);
        ToolTipService.SetToolTip(_toolButtons[0], _text.DistanceTool);
        ToolTipService.SetToolTip(_toolButtons[1], _text.RadiusTool);
        ToolTipService.SetToolTip(_toolButtons[2], _text.AngleTool);
        ToolTipService.SetToolTip(_clearButton, _text.Clear);
        AutomationProperties.SetName(_boundsButton, _text.BoundsTool);
        AutomationProperties.SetName(_toolButtons[0], _text.DistanceTool);
        AutomationProperties.SetName(_toolButtons[1], _text.RadiusTool);
        AutomationProperties.SetName(_toolButtons[2], _text.AngleTool);
        AutomationProperties.SetName(_clearButton, _text.Clear);
    }

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (_drawing is null || _drawing.Bounds.IsEmpty)
            return;

        if (_fitPending && sender.ActualWidth > 0 && sender.ActualHeight > 0)
        {
            ApplyFit((float)sender.ActualWidth, (float)sender.ActualHeight);
            _fitPending = false;
        }

        _painter ??= new DrawingPainter(sender, _drawing);
        bool dark = ActualTheme == ElementTheme.Dark;
        _painter.Paint(args.DrawingSession, _scale, _origin, rgb => Ink(rgb, dark));
        DrawOverlay(args.DrawingSession);
    }

    private void ApplyFit(float width, float height)
    {
        var bounds = _drawing!.Bounds;
        float drawingWidth = (float)Math.Max(bounds.Width, 1e-6);
        float drawingHeight = (float)Math.Max(bounds.Height, 1e-6);
        _scale = Math.Max(1e-6f, Math.Min((width - 2 * FitMargin) / drawingWidth, (height - 2 * FitMargin) / drawingHeight));
        _origin = new Vector2((width - drawingWidth * _scale) / 2, (height + drawingHeight * _scale) / 2);
    }

    // The painter places the lower-left corner of the drawing at the origin, Y up
    private Vector2 ToScreen(Point2 point)
    {
        var bounds = _drawing!.Bounds;
        return new Vector2(
            _origin.X + (float)((point.X - bounds.MinX) * _scale),
            _origin.Y - (float)((point.Y - bounds.MinY) * _scale));
    }

    private Point2 ToDrawing(Vector2 screen)
    {
        var bounds = _drawing!.Bounds;
        return new Point2(bounds.MinX + (screen.X - _origin.X) / _scale, bounds.MinY - (screen.Y - _origin.Y) / _scale);
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        float factor = MathF.Pow(1.2f, point.Properties.MouseWheelDelta / 120f);
        var cursor = new Vector2((float)point.Position.X, (float)point.Position.Y);
        _origin = cursor - (cursor - _origin) * factor;
        _scale *= factor;
        _autoFit = false;
        _fitPending = false;
        _canvas.Invalidate();
        e.Handled = true;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed && !point.Properties.IsMiddleButtonPressed)
            return;

        _dragging = true;
        _pressMoved = false;
        _lastPointer = new Vector2((float)point.Position.X, (float)point.Position.Y);
        _pressPointer = _lastPointer;
        CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var position = e.GetCurrentPoint(this).Position;
        var current = new Vector2((float)position.X, (float)position.Y);
        if (!_dragging)
        {
            if (_tool != MeasureTool.None && _measure is { } measure && _drawing is not null)
                SetHover(measure.Pick(ToDrawing(current), SnapDistance / _scale));
            return;
        }

        // A click that wobbles a little still measures; only a real drag pans.
        if (!_pressMoved && Vector2.Distance(current, _pressPointer) < ClickSlop)
            return;
        _pressMoved = true;

        _origin += current - _lastPointer;
        _lastPointer = current;
        _autoFit = false;
        _fitPending = false;
        _canvas.Invalidate();
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging)
            return;

        _dragging = false;
        ReleasePointerCapture(e.Pointer);

        if (!_pressMoved && _tool != MeasureTool.None && _measure is { } measure && _drawing is not null)
        {
            var position = e.GetCurrentPoint(this).Position;
            var pick = measure.Pick(ToDrawing(new Vector2((float)position.X, (float)position.Y)), SnapDistance / _scale);
            AddPick(pick, exact: e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control));
        }
    }

    private void SetHover(DrawingPick? pick)
    {
        if (pick == _hover)
            return;
        _hover = pick;
        _canvas.Invalidate();
    }

    private void SelectTool(MeasureTool tool)
    {
        _tool = tool;
        for (int i = 0; i < _toolButtons.Length; i++)
            _toolButtons[i].IsChecked = (int)tool == i + 1;

        _pending.Clear();
        _hover = null;
        _notice = null;
        if (tool != MeasureTool.None)
            PrepareMeasure();
        UpdateOverlay();
    }

    // A laser nest holds tens of thousands of pieces; they are put in order once per drawing, off the UI thread.
    private void PrepareMeasure()
    {
        if (_measure is not null || _measurePreparing || _drawing is not { } drawing)
            return;

        _measurePreparing = true;
        _ = PrepareMeasureAsync(drawing, _measureGeneration);
    }

    private async Task PrepareMeasureAsync(Drawing2D drawing, int generation)
    {
        DrawingMeasure? measure = null;
        try
        {
            measure = await Task.Run(() => new DrawingMeasure(drawing));
        }
        catch (Exception ex)
        {
            CadViewLog.Write?.Invoke($"The drawing of {drawing.Primitives.Count} primitives could not be prepared for measuring", ex);
        }

        // Continues on the UI thread. A newer drawing has its own preparation running, and its state is not touched.
        if (generation != _measureGeneration)
            return;

        _measurePreparing = false;
        _measure = measure;
        if (measure is null)
            _notice = _text.MeasureFailed;
        UpdateOverlay();
    }

    private void ClearMeasurements()
    {
        _pending.Clear();
        _measurements.Clear();
        _placementMeasurement = null;
        _notice = null;
        UpdateOverlay();
        _ = SaveAnnotationsAsync();
    }

    /// <param name="exact">Ctrl was held: the point itself, even on a hole.</param>
    private void AddPick(DrawingPick pick, bool exact)
    {
        _notice = null;
        if (_placementMeasurement is { } pendingPlacement)
        {
            AddMeasurement(pendingPlacement with { Placement = pick.Point });
            UpdateOverlay();
            return;
        }
        switch (_tool)
        {
            case MeasureTool.Distance:
                // A hole is measured from its centre, the way drawings dimension holes
                if (!exact && DrawingMeasure.HoleOf(pick) is { } hole)
                    pick = pick with { Point = hole.Center, Snap = DrawingSnap.Center };
                _pending.Add(pick);
                if (_pending.Count == 2)
                {
                    _placementMeasurement = DistanceBetween(_pending[0], _pending[1], exact);
                    _pending.Clear();
                    _notice = "Choose the dimension line position";
                }
                break;

            case MeasureTool.Radius:
                if (pick.Curve is { Shape: CurveShape.Arc } arc)
                    AddMeasurement(CircleMeasurement(arc));
                else
                    _notice = _text.DrawingNoArc;
                break;

            case MeasureTool.Angle:
                if (DrawingMeasure.SegmentOf(pick) is null)
                {
                    _notice = _text.DrawingAnglePrompt;
                    break;
                }

                _pending.Add(pick);
                if (_pending.Count == 2)
                    AddMeasurement(AngleBetween(_pending[0], _pending[1]));

                break;
        }

        UpdateOverlay();
    }

    private void AddMeasurement(Measurement measurement)
    {
        _pending.Clear();
        _placementMeasurement = null;
        _measurements.Add(measurement);
        _ = SaveAnnotationsAsync();
    }

    private double UnitScale => _drawing?.MillimetersPerUnit ?? 1;

    private string UnitName => _drawing?.MillimetersPerUnit is null ? _text.DrawingUnits : _text.Millimeters;

    private Measurement DistanceBetween(DrawingPick first, DrawingPick second, bool exact)
    {
        var a = first.Point;
        var b = second.Point;
        double dx = Math.Abs(b.X - a.X) * UnitScale, dy = Math.Abs(b.Y - a.Y) * UnitScale;
        double distance = Math.Sqrt(dx * dx + dy * dy);
        string length = Format(distance);

        var p = exact ? null : DrawingMeasure.HoleOf(first);
        var q = exact ? null : DrawingMeasure.HoleOf(second);
        DrawingCurve[]? holes = (p, q) switch
        {
            ({ } x, { } y) => [x, y],
            ({ } x, null) => [x],
            (null, { } y) => [y],
            _ => null,
        };

        string detail = p is not null && q is not null
            ? string.Format(
                CultureInfo.CurrentCulture,
                _text.DrawingCentresFormat,
                length,
                UnitName,
                Format(Math.Max(0, distance - (p.Radius + q.Radius) * UnitScale)),
                Format(dx),
                Format(dy))
            : string.Format(CultureInfo.CurrentCulture, _text.DrawingDistanceFormat, length, UnitName, Format(dx), Format(dy));

        return new Measurement(MeasurementKind.Distance, [a, b], null, length + " " + UnitName, detail, holes);
    }

    private Measurement AngleBetween(DrawingPick first, DrawingPick second)
    {
        var (a1, b1) = DrawingMeasure.SegmentOf(first)!.Value;
        var (a2, b2) = DrawingMeasure.SegmentOf(second)!.Value;

        // Parallel lines meet nowhere: nought degrees, shown between the picks
        var (vertex, degrees) = DrawingMeasure.Angle(first, second) ?? (first.Point, 0);
        string value = degrees.ToString("0.#", CultureInfo.CurrentCulture);
        return new Measurement(
            MeasurementKind.Angle,
            [vertex, first.Point, second.Point],
            null,
            value + "°",
            string.Format(CultureInfo.CurrentCulture, _text.AngleFormat, value),
            Segments: [a1, b1, a2, b2]);
    }

    private Measurement CircleMeasurement(DrawingCurve arc)
    {
        double radius = arc.Radius * UnitScale;
        string r = Format(radius);
        string d = Format(radius * 2);
        return new Measurement(
            MeasurementKind.Circle,
            [arc.Center],
            arc,
            "R " + r + " · ⌀ " + d,
            string.Format(CultureInfo.CurrentCulture, _text.RadiusFormat, r, d, UnitName));
    }

    private static string Format(double value) => CadMeshView.FormatLength((float)value);

    private void UpdateOverlay()
    {
        var lines = new List<string>();
        if (_drawing is { Bounds.IsEmpty: false } drawing)
        {
            if (_boundsButton.IsChecked == true)
            {
                lines.Add(string.Format(
                    CultureInfo.CurrentCulture,
                    _text.DrawingBoundsFormat,
                    Format(drawing.Bounds.Width * UnitScale),
                    Format(drawing.Bounds.Height * UnitScale),
                    UnitName));
            }

            if (_measurements.Count > 0)
                lines.Add(_measurements[^1].Detail);

            if (_tool != MeasureTool.None)
            {
                if (_measurePreparing)
                    lines.Add(_text.Preparing);
                else if (_notice is not null)
                    lines.Add(_notice);
                else if (_measurements.Count == 0 || _pending.Count > 0)
                    lines.Add(_tool switch
                    {
                        MeasureTool.Distance => _text.DrawingDistancePrompt,
                        MeasureTool.Radius => _text.DrawingRadiusPrompt,
                        _ => _text.DrawingAnglePrompt,
                    });
            }

            if (lines.Count > 0 && drawing.MillimetersPerUnit is null)
                lines.Add(_text.DrawingUnitsUnknown);
        }

        _status.Text = string.Join(Environment.NewLine, lines);
        _statusBar.Visibility = lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _canvas.Invalidate();
    }

    private void DrawOverlay(CanvasDrawingSession session)
    {
        var accent = Application.Current?.Resources.TryGetValue("SystemAccentColor", out var value) == true && value is Color color
            ? color
            : Color.FromArgb(255, 0, 120, 215);
        bool dark = ActualTheme == ElementTheme.Dark;
        var labelBack = dark ? Color.FromArgb(220, 32, 32, 32) : Color.FromArgb(230, 255, 255, 255);
        var labelInk = dark ? Colors.White : Colors.Black;
        using var format = new CanvasTextFormat { FontSize = 12, WordWrapping = CanvasWordWrapping.NoWrap };

        if (_boundsButton.IsChecked == true && _drawing is { Bounds.IsEmpty: false } drawing)
        {
            var corner = ToScreen(new Point2(drawing.Bounds.MinX, drawing.Bounds.MaxY));
            var opposite = ToScreen(new Point2(drawing.Bounds.MaxX, drawing.Bounds.MinY));
            session.DrawRectangle(corner.X, corner.Y, opposite.X - corner.X, opposite.Y - corner.Y,
                Color.FromArgb(160, accent.R, accent.G, accent.B), 1f, CadMeshView.DashedStroke);
        }

        foreach (var measurement in _measurements)
        {
            Vector2 anchor;
            if (measurement.Kind == MeasurementKind.Circle && measurement.Circle is { } circle)
            {
                DrawArc(session, circle, accent);
                anchor = ToScreen(circle.Center);
                CadMeshView.DrawCross(session, anchor, accent);
            }
            else if (measurement.Kind == MeasurementKind.Angle && measurement.Segments is { } segments)
            {
                anchor = DrawAngle(session, measurement.Points, segments, accent);
            }
            else
            {
                var a = ToScreen(measurement.Points[0]);
                var b = ToScreen(measurement.Points[1]);
                if (measurement.Kind == MeasurementKind.Distance && measurement.Placement is { } placement)
                    anchor = DrawPlacedDimension(session, a, b, ToScreen(placement), accent);
                else
                {
                    if (measurement.Kind == MeasurementKind.Distance)
                        session.DrawLine(a, b, accent, 2f);
                    else
                        session.DrawLine(a, b, accent, 1f, CadMeshView.DashedStroke);
                    CadMeshView.DrawPoint(session, a, accent);
                    CadMeshView.DrawPoint(session, b, accent);
                    anchor = (a + b) / 2;
                }
            }

            foreach (var hole in measurement.Holes ?? [])
                DrawArc(session, hole, accent);

            CadMeshView.DrawLabel(session, format, measurement.Label, anchor, labelBack, labelInk);
        }

        foreach (var pick in _pending)
            CadMeshView.DrawPoint(session, ToScreen(pick.Point), accent);

        if (_placementMeasurement is { } pending && pending.Points.Length >= 2)
        {
            var a = ToScreen(pending.Points[0]);
            var b = ToScreen(pending.Points[1]);
            session.DrawLine(a, b, Color.FromArgb(110, accent.R, accent.G, accent.B), 1f, CadMeshView.DashedStroke);
        }

        if (_hover is { } hover)
        {
            if (_tool != MeasureTool.Angle && hover.Curve is { Shape: CurveShape.Arc } arc
                && (_tool == MeasureTool.Radius || DrawingMeasure.HoleOf(hover) is not null))
                DrawArc(session, arc, accent);

            var at = ToScreen(hover.Point);
            switch (hover.Snap)
            {
                case DrawingSnap.End:
                    session.DrawRectangle(at.X - 5, at.Y - 5, 10, 10, accent, 2f);
                    break;
                case DrawingSnap.Middle:
                    session.DrawLine(at + new Vector2(-6, 5), at + new Vector2(6, 5), accent, 2f);
                    session.DrawLine(at + new Vector2(-6, 5), at + new Vector2(0, -6), accent, 2f);
                    session.DrawLine(at + new Vector2(6, 5), at + new Vector2(0, -6), accent, 2f);
                    break;
                case DrawingSnap.Center:
                    CadMeshView.DrawCross(session, at, accent);
                    session.DrawCircle(at, 6, accent, 1.5f);
                    break;
                case DrawingSnap.Near:
                    session.DrawLine(at - new Vector2(6, 0), at + new Vector2(6, 0), accent, 2f);
                    session.DrawLine(at - new Vector2(0, 6), at + new Vector2(0, 6), accent, 2f);
                    break;
                default:
                    session.DrawCircle(at, 4, accent, 1.5f);
                    break;
            }
        }
    }

    /// <summary>
    /// An angle the way a drawing dimensions it: the two lines highlighted and, where they stop short, extended to their
    /// vertex with thin dashes; an arc between them with arrowheads at both ends.
    /// </summary>
    /// <returns>Where the label goes: outside the middle of the arc.</returns>
    private Vector2 DrawAngle(CanvasDrawingSession session, Point2[] points, Point2[] segments, Color color)
    {
        var vertex = ToScreen(points[0]);
        var first = ToScreen(points[1]);
        var second = ToScreen(points[2]);

        for (int i = 0; i < 4; i += 2)
        {
            var a = ToScreen(segments[i]);
            var b = ToScreen(segments[i + 1]);
            session.DrawLine(a, b, color, 2f);

            // The end of the line nearer the vertex is extended to it when the lines do not reach each other
            var near = Vector2.Distance(a, vertex) <= Vector2.Distance(b, vertex) ? a : b;
            if (Vector2.Distance(near, vertex) > 2 && DistanceToSegment(vertex, a, b) > 2)
                session.DrawLine(near, vertex, color, 1f, CadMeshView.DashedStroke);
        }

        float reach = Math.Min(Vector2.Distance(vertex, first), Vector2.Distance(vertex, second));
        float radius = Math.Clamp(reach * 0.6f, 24f, 72f);
        double start = Math.Atan2(first.Y - vertex.Y, first.X - vertex.X);
        double end = Math.Atan2(second.Y - vertex.Y, second.X - vertex.X);
        double sweep = end - start;
        while (sweep > Math.PI)
            sweep -= 2 * Math.PI;
        while (sweep < -Math.PI)
            sweep += 2 * Math.PI;

        Vector2 At(double angle) => vertex + new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle)) * radius;

        const int Steps = 48;
        var previous = At(start);
        for (int i = 1; i <= Steps; i++)
        {
            var next = At(start + sweep * i / Steps);
            session.DrawLine(previous, next, color, 1.5f);
            previous = next;
        }

        DrawArrowhead(session, At(start), start - Math.Sign(sweep) * Math.PI / 2, color);
        DrawArrowhead(session, At(end), end + Math.Sign(sweep) * Math.PI / 2, color);

        return At(start + sweep / 2) + new Vector2((float)Math.Cos(start + sweep / 2), (float)Math.Sin(start + sweep / 2)) * 4;
    }

    /// <param name="direction">Where the arrow points, in screen radians.</param>
    private static void DrawArrowhead(CanvasDrawingSession session, Vector2 tip, double direction, Color color)
    {
        const float Length = 8f;
        const double Spread = 0.4;
        var left = tip - new Vector2((float)Math.Cos(direction - Spread), (float)Math.Sin(direction - Spread)) * Length;
        var right = tip - new Vector2((float)Math.Cos(direction + Spread), (float)Math.Sin(direction + Spread)) * Length;
        session.DrawLine(tip, left, color, 1.5f);
        session.DrawLine(tip, right, color, 1.5f);
    }

    private static float DistanceToSegment(Vector2 point, Vector2 a, Vector2 b)
    {
        var along = b - a;
        float lengthSquared = along.LengthSquared();
        float t = lengthSquared > 0 ? Math.Clamp(Vector2.Dot(point - a, along) / lengthSquared, 0, 1) : 0;
        return Vector2.Distance(point, a + along * t);
    }

    private Vector2 DrawPlacedDimension(CanvasDrawingSession session, Vector2 a, Vector2 b, Vector2 placement, Color color)
    {
        var direction = b - a;
        float length = direction.Length();
        if (length < 0.001f)
            return (a + b) / 2;
        direction /= length;
        var normal = new Vector2(-direction.Y, direction.X);
        float offset = Vector2.Dot(placement - a, normal);
        var shift = normal * offset;
        var dimA = a + shift;
        var dimB = b + shift;
        session.DrawLine(a, a + shift + normal * MathF.Sign(offset == 0 ? 1 : offset) * 5, color, 1f);
        session.DrawLine(b, b + shift + normal * MathF.Sign(offset == 0 ? 1 : offset) * 5, color, 1f);
        session.DrawLine(dimA, dimB, color, 1.5f);
        DrawArrowhead(session, dimA, Math.Atan2(direction.Y, direction.X), color);
        DrawArrowhead(session, dimB, Math.Atan2(-direction.Y, -direction.X), color);
        return (dimA + dimB) / 2;
    }

    private async Task SaveAnnotationsAsync()
    {
        try
        {
            var dimensions = _measurements.Where(m => m.Kind == MeasurementKind.Distance && m.Placement is not null)
                .Select(m => new DimensionAnnotation
                {
                    Space = AnnotationSpace.Drawing2D,
                    Kind = DimensionKind.Linear,
                    AnchorPoints = m.Points.Take(2).Select(p => new[] { p.X, p.Y }).ToArray(),
                    Placement = [m.Placement!.Value.X, m.Placement.Value.Y],
                    LabelOverride = m.Label,
                }).ToList();
            var sourceIdentity = _annotationDocument?.SourceIdentity ?? "unsaved";
            var document = new DimensionAnnotationDocument
            {
                SourceIdentity = sourceIdentity,
                Dimensions = dimensions,
            };
            _annotationDocument = document;
            AnnotationsChanged?.Invoke(document);
            await Task.CompletedTask;
        }
        catch (Exception ex)
        {
            _notice = "Could not prepare dimensions: " + ex.Message;
            UpdateOverlay();
        }
    }

    private static double Distance(Point2 a, Point2 b)
    {
        double x = b.X - a.X, y = b.Y - a.Y;
        return Math.Sqrt(x * x + y * y);
    }

    private void DrawArc(CanvasDrawingSession session, DrawingCurve arc, Color color)
    {
        var points = arc.Points;
        var previous = ToScreen(points[0]);
        int count = arc.Closed ? points.Length : points.Length - 1;
        for (int i = 1; i <= count; i++)
        {
            var next = ToScreen(points[i % points.Length]);
            session.DrawLine(previous, next, color, 2f);
            previous = next;
        }
    }

    private void ResetPainter()
    {
        _painter?.Dispose();
        _painter = null;
    }
}
