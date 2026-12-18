using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using PeekLet.Images;

namespace PeekLet.Controls;

// Shows one picture and lets the user move around it: wheel to zoom at the pointer, drag to pan, double-click to jump
// between "fit" and actual size, quarter-turn rotation. Everything moves with a little inertia (frame-rate independent),
// and a new picture arrives over the old one with a short dissolve. The picture is positioned with a matrix on a layer of
// its natural size, so vectors stay crisp at any zoom and bitmaps are never copied.
internal sealed class ImageViewport : Grid
{
    private const double MaximumDeviceZoom = 32;     // pixels on screen per picture pixel
    private const double Settle = 0.0005;
    private const double ZoomStep = 1.25;

    private sealed class Layer
    {
        public required Canvas Slot { get; init; }     // takes part in enter / leave motion; a canvas never squeezes the picture into the view
        public required Grid Body { get; init; }       // natural size, carries the view matrix
        public required Image Picture { get; init; }
        public required Rectangle Checker { get; init; }
        public required MatrixTransform Matrix { get; init; }
        public double Width, Height;
        public bool IsVector, IsReduced;
        public double SourcePixelsPerPicturePixel = 1;
        // For a picture on its way out: how it lay in the view when it was replaced, so it can follow the window as that resizes.
        public Matrix LeavingMatrix;
        public double LeavingViewWidth, LeavingViewHeight;
    }

    private enum Mode { Fit, Free }

    private Layer? _layer;
    private readonly List<Layer> _leaving = [];
    private Mode _mode = Mode.Fit;
    private double _scale = 1, _targetScale = 1;               // DIPs per picture pixel
    private Vector _offset, _targetOffset;                     // DIPs from the centre
    private double _angle, _targetAngle;                       // degrees
    private int _quarterTurns;
    private bool _animating;
    private TimeSpan _lastFrame;
    private bool _fullRequested;

    private bool _panning;
    private Point _panStart;
    private Vector _panOrigin;

    private DispatcherTimer? _animation;
    private AnimationFrames? _frames;
    private int _frameIndex;

    private static readonly Brush CheckerBrush = BuildChecker();

    public ImageViewport()
    {
        ClipToBounds = true;
        Background = Brushes.Transparent; // hit-testable
        SizeChanged += (_, _) => OnViewSizeChanged();
    }

    // Raised when the scale changed (device zoom, 1.0 = actual size) so the dock can show it.
    public event Action<double>? ZoomChanged;
    // The picture on screen holds fewer pixels than the original and the zoom now needs more.
    public event Action? FullResolutionNeeded;
    // The pointer went down on the picture while it is not pannable: the window may be dragged by it.
    public event Action? DragWindowRequested;

    public bool HasPicture => _layer is not null;
    public bool IsFit => _mode == Mode.Fit;
    public bool IsAnimated => _frames is not null;
    public bool IsAnimationPlaying => _animation is { IsEnabled: true };
    public int QuarterTurns => _quarterTurns;
    public bool ViewportIsVector => _layer?.IsVector ?? false;

    // The pointer shape that belongs to the view: a hand where the picture can be dragged.
    public void RestoreCursor() => Cursor = CanPan ? Cursors.Hand : null;

    private double Dpi => VisualTreeHelper.GetDpi(this).DpiScaleX;
    public double DeviceZoom => _scale * Dpi;

    // The picture's size as it lies on screen after rotation, in picture pixels.
    public Size RotatedSize => _layer is null ? default : (_quarterTurns % 2 == 0 ? new Size(_layer.Width, _layer.Height) : new Size(_layer.Height, _layer.Width));

    // ---- showing pictures --------------------------------------------------------------------------------------------

    // direction: +1 arrived from the right (a later picture), -1 from the left. animate: dissolve from the old picture.
    public void Show(ImageSource source, double width, double height, bool reduced, bool hasAlpha, bool isVector, int direction, bool animate)
    {
        StopAnimation();
        var old = _layer;
        if (old is not null)
        {
            old.LeavingMatrix = old.Matrix.Matrix;
            old.LeavingViewWidth = ActualWidth;
            old.LeavingViewHeight = ActualHeight;
            _leaving.Add(old);
        }
        // How different the two pictures are decides how much motion the change deserves: a swap between similar frames
        // stays a quiet dissolve, a jump between very different sizes gets a visible scale.
        var jump = old is null ? 0 : Math.Abs(Math.Log(Math.Max(1, width) * Math.Max(1, height) / Math.Max(1.0, old.Width * old.Height))) / 2;
        var layer = CreateLayer(source, width, height, reduced, hasAlpha, isVector);
        _layer = layer;
        _quarterTurns = 0;
        _angle = _targetAngle = 0;
        _mode = Mode.Fit;
        _offset = _targetOffset = default;
        _scale = _targetScale = FitScale();
        _fullRequested = false;
        ApplyMatrix();
        Children.Add(layer.Slot);

        if (old is not null)
        {
            if (animate && Motion.Enabled)
            {
                Panel.SetZIndex(old.Slot, 0);
                Panel.SetZIndex(layer.Slot, 1);
                var depth = Math.Clamp(jump / 2.5, 0, 1);
                Motion.Leave(old.Slot, () => { _leaving.Remove(old); Children.Remove(old.Slot); }, dx: -14 * direction, scale: 1 - 0.015 - 0.05 * depth, milliseconds: 200);
                Motion.Enter(layer.Slot, dx: 22 * direction, scale: 0.985 - 0.12 * depth, milliseconds: 340 + (int)(80 * depth));
            }
            else { _leaving.Remove(old); Children.Remove(old.Slot); }
        }
        else if (animate) Motion.Enter(layer.Slot, scale: 0.97, milliseconds: 320);
        ZoomChanged?.Invoke(DeviceZoom);
        UpdateScalingMode();
    }

    // The same picture with more pixels (zoomed in past what the first decode holds).
    public void SetFullResolution(ImageSource source)
    {
        if (_layer is null) return;
        _layer.Picture.Source = source;
        _layer.IsReduced = false;
        _layer.SourcePixelsPerPicturePixel = 1;
    }

    public void Clear()
    {
        StopAnimation();
        foreach (var slot in Children.OfType<Canvas>().ToList())
        {
            Motion.Reset(slot);
            foreach (var picture in slot.Children.OfType<Grid>().SelectMany(body => body.Children.OfType<Image>()))
                picture.ClearValue(Image.SourceProperty);
        }
        Children.Clear();
        _layer = null;
        _leaving.Clear();
        _frames = null;
        StopFrameClock();
    }

    private Layer CreateLayer(ImageSource source, double width, double height, bool reduced, bool hasAlpha, bool isVector)
    {
        var picture = new Image { Source = source, Stretch = Stretch.Fill, Width = width, Height = height, SnapsToDevicePixels = false };
        RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
        var checker = new Rectangle { Width = width, Height = height, Fill = CheckerBrush, Visibility = hasAlpha ? Visibility.Visible : Visibility.Collapsed, IsHitTestVisible = false };
        var matrix = new MatrixTransform();
        var body = new Grid { Width = width, Height = height, RenderTransform = matrix, UseLayoutRounding = false };
        body.Children.Add(checker);
        body.Children.Add(picture);
        var slot = new Canvas { IsHitTestVisible = false, RenderTransformOrigin = new Point(0.5, 0.5) };
        slot.Children.Add(body);
        double sourceWidth = (source as System.Windows.Media.Imaging.BitmapSource)?.PixelWidth ?? width;
        return new Layer
        {
            Slot = slot, Body = body, Picture = picture, Checker = checker, Matrix = matrix, Width = width, Height = height,
            IsVector = isVector, IsReduced = reduced, SourcePixelsPerPicturePixel = isVector || width <= 0 ? 1 : sourceWidth / width
        };
    }

    // A quiet two-tone chequer for transparent pictures: visible enough to read as "nothing here", too dim to compete.
    private static Brush BuildChecker()
    {
        var drawing = new DrawingGroup();
        drawing.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(0x1D, 0x1D, 0x20)), null, new RectangleGeometry(new Rect(0, 0, 16, 16))));
        drawing.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(0x27, 0x27, 0x2B)), null,
            new GeometryGroup { Children = { new RectangleGeometry(new Rect(0, 0, 8, 8)), new RectangleGeometry(new Rect(8, 8, 8, 8)) } }));
        var brush = new DrawingBrush(drawing) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 16, 16), ViewportUnits = BrushMappingMode.Absolute, Stretch = Stretch.None };
        brush.Freeze();
        return brush;
    }

    // ---- the view ----------------------------------------------------------------------------------------------------

    private double FitScale()
    {
        if (_layer is null || ActualWidth <= 0 || ActualHeight <= 0) return 1;
        var size = RotatedSize;
        var fit = Math.Min(ActualWidth / size.Width, ActualHeight / size.Height);
        // A small raster is not stretched past a few times its size (it would only get blurry); a vector has no such limit.
        if (!_layer.IsVector)
        {
            var natural = 1 / Dpi;
            var longSide = Math.Max(size.Width, size.Height) * natural;
            var limit = longSide >= 256 ? natural : natural * Math.Min(4, 256 / Math.Max(1, longSide));
            fit = Math.Min(fit, limit);
        }
        return fit;
    }

    private double MaximumScale => Math.Max(MaximumDeviceZoom / Dpi, FitScale());

    // A picture on its way out keeps its place relative to the view while the window around it changes size, instead of
    // being cut off by the shrinking edges.
    private void FollowView()
    {
        foreach (var layer in _leaving)
        {
            if (layer.LeavingViewWidth <= 0 || layer.LeavingViewHeight <= 0) continue;
            var k = Math.Min(ActualWidth / layer.LeavingViewWidth, ActualHeight / layer.LeavingViewHeight);
            var matrix = layer.LeavingMatrix;
            matrix.Translate(-layer.LeavingViewWidth / 2, -layer.LeavingViewHeight / 2);
            matrix.Scale(k, k);
            matrix.Translate(SnapToPixel(ActualWidth / 2), SnapToPixel(ActualHeight / 2));
            layer.Matrix.Matrix = matrix;
        }
    }

    private void OnViewSizeChanged()
    {
        FollowView();
        if (_layer is null) return;
        if (_mode == Mode.Fit) _scale = _targetScale = FitScale();
        else ClampTarget(snap: true);
        ApplyMatrix();
        ZoomChanged?.Invoke(DeviceZoom);
    }

    // The picture's centre sits on a whole device pixel: a half-pixel centre makes the picture shimmer while the window around
    // it changes size by one pixel at a time.
    private double SnapToPixel(double value) => Math.Round(value * Dpi) / Dpi;

    private void ApplyMatrix()
    {
        if (_layer is null) return;
        var matrix = Matrix.Identity;
        matrix.Translate(-_layer.Width / 2, -_layer.Height / 2);
        matrix.Scale(_scale, _scale);
        matrix.Rotate(_angle);
        matrix.Translate(SnapToPixel(ActualWidth / 2 + _offset.X), SnapToPixel(ActualHeight / 2 + _offset.Y));
        _layer.Matrix.Matrix = matrix;
    }

    // Keeps the picture from being dragged away: when it is bigger than the view it must still cover it, when smaller it
    // stays centred.
    private void ClampTarget(bool snap = false)
    {
        if (_layer is null) return;
        var size = RotatedSize;
        double width = size.Width * _targetScale, height = size.Height * _targetScale;
        var maxX = Math.Max(0, (width - ActualWidth) / 2);
        var maxY = Math.Max(0, (height - ActualHeight) / 2);
        _targetOffset = new Vector(Math.Clamp(_targetOffset.X, -maxX, maxX), Math.Clamp(_targetOffset.Y, -maxY, maxY));
        if (snap) _offset = _targetOffset;
    }

    // Zooms to a target scale keeping the picture point under 'anchor' (view coordinates) where it is.
    private void ZoomTo(double scale, Point anchor, bool animate = true)
    {
        if (_layer is null) return;
        var fit = FitScale();
        scale = Math.Clamp(scale, fit, MaximumScale);
        var from = _targetScale;
        var around = new Vector(anchor.X - ActualWidth / 2, anchor.Y - ActualHeight / 2);
        var ratio = from > 0 ? scale / from : 1;
        _targetOffset = around - ratio * (around - _targetOffset);
        _targetScale = scale;
        if (scale <= fit * 1.001)
        {
            _mode = Mode.Fit;
            _targetScale = fit;
            _targetOffset = default;
        }
        else
        {
            _mode = Mode.Free;
            ClampTarget();
        }
        Cursor = CanPan ? Cursors.Hand : null;
        StartMotion(animate);
        UpdateScalingMode();
        RequestFullResolutionIfNeeded();
        ZoomChanged?.Invoke(_targetScale * Dpi);
    }

    private void RequestFullResolutionIfNeeded()
    {
        if (_layer is not { IsReduced: true } || _fullRequested) return;
        // Needed once one picture pixel covers more screen pixels than the reduced copy has pixels for it.
        if (_targetScale * Dpi > _layer.SourcePixelsPerPicturePixel * 1.02)
        {
            _fullRequested = true;
            FullResolutionNeeded?.Invoke();
        }
    }

    private bool CanPan
    {
        get
        {
            if (_layer is null) return false;
            var size = RotatedSize;
            return size.Width * _targetScale > ActualWidth + 0.5 || size.Height * _targetScale > ActualHeight + 0.5;
        }
    }

    // Pixels become visible squares past a few times magnification: that is a pixel-art picture's honest look.
    private void UpdateScalingMode()
    {
        if (_layer is null) return;
        var nearest = _targetScale * Dpi >= 3 && !_layer.IsVector;
        RenderOptions.SetBitmapScalingMode(_layer.Picture, nearest ? BitmapScalingMode.NearestNeighbor : _inMotion ? BitmapScalingMode.Linear : BitmapScalingMode.HighQuality);
    }

    private bool _inMotion;

    // While the window around the picture changes size every frame, pictures are kept as one cached texture that the graphics
    // card merely scales (bilinear), instead of being resampled with the high-quality filter on every step.
    public void SetMotion(bool moving)
    {
        if (_inMotion == moving) return;
        _inMotion = moving;
        foreach (var layer in _leaving.Append(_layer))
        {
            if (layer is null || layer.IsVector) continue;
            layer.Picture.CacheMode = moving ? new BitmapCache(1) : null;
            if (layer != _layer) RenderOptions.SetBitmapScalingMode(layer.Picture, moving ? BitmapScalingMode.Linear : BitmapScalingMode.HighQuality);
        }
        UpdateScalingMode();
    }

    public void ZoomIn() => ZoomBy(ZoomStep);
    public void ZoomOut() => ZoomBy(1 / ZoomStep);

    private void ZoomBy(double factor)
        => ZoomTo(_targetScale * factor, new Point(ActualWidth / 2, ActualHeight / 2));

    public void Fit()
    {
        if (_layer is null) return;
        _mode = Mode.Fit;
        _targetScale = FitScale();
        _targetOffset = default;
        Cursor = null;
        StartMotion(true);
        UpdateScalingMode();
        ZoomChanged?.Invoke(_targetScale * Dpi);
    }

    // One picture pixel per screen pixel, around the middle (or around the pointer, for a double-click).
    public void ActualSize(Point? anchor = null)
    {
        if (_layer is null) return;
        ZoomTo(1 / Dpi, anchor ?? new Point(ActualWidth / 2, ActualHeight / 2));
        // Smaller than the view: actual size equals "centred, unscaled", which is still a valid free view.
        if (_mode == Mode.Fit && Math.Abs(FitScale() - 1 / Dpi) > 0.001) _targetScale = 1 / Dpi;
    }

    public void ToggleActualSize(Point? anchor = null)
    {
        if (_mode == Mode.Fit && Math.Abs(_targetScale * Dpi - 1) > 0.01) ActualSize(anchor);
        else Fit();
    }

    public void RotateRight()
    {
        if (_layer is null) return;
        _quarterTurns = (_quarterTurns + 1) % 4;
        _targetAngle += 90;
        if (_mode == Mode.Fit) _targetScale = FitScale();
        else { _targetScale = Math.Clamp(_targetScale, FitScale(), MaximumScale); ClampTarget(); }
        // Panning offsets turn with the picture.
        _targetOffset = new Vector(-_targetOffset.Y, _targetOffset.X);
        ClampTarget();
        StartMotion(true);
    }

    // ---- motion ------------------------------------------------------------------------------------------------------

    private void StartMotion(bool animate)
    {
        if (!animate || !Motion.Enabled)
        {
            _scale = _targetScale; _offset = _targetOffset; _angle = _targetAngle;
            ApplyMatrix();
            return;
        }
        if (_animating) return;
        _animating = true;
        _lastFrame = TimeSpan.Zero;
        CompositionTarget.Rendering += OnFrame;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        var time = ((RenderingEventArgs)e).RenderingTime;
        var elapsed = _lastFrame == TimeSpan.Zero ? 1.0 / 60 : (time - _lastFrame).TotalSeconds;
        if (elapsed <= 0) return;
        _lastFrame = time;

        // Exponential approach: the same feel at 60 and at 144 Hz.
        var k = 1 - Math.Exp(-elapsed / 0.06);
        _scale += (_targetScale - _scale) * k;
        _offset += (_targetOffset - _offset) * k;
        _angle += (_targetAngle - _angle) * (1 - Math.Exp(-elapsed / 0.075));

        var done = Math.Abs(_targetScale - _scale) < Settle * _targetScale && (_targetOffset - _offset).Length < 0.1 && Math.Abs(_targetAngle - _angle) < 0.05;
        if (done)
        {
            _scale = _targetScale; _offset = _targetOffset; _angle = _targetAngle;
            if (Math.Abs(_angle) >= 360) { _targetAngle %= 360; _angle = _targetAngle; }
            StopFrameClock();
        }
        ApplyMatrix();
    }

    private void StopFrameClock()
    {
        if (!_animating) return;
        _animating = false;
        CompositionTarget.Rendering -= OnFrame;
    }

    // ---- input -------------------------------------------------------------------------------------------------------

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_layer is null) return;
        var factor = Math.Pow(1.0015, e.Delta);   // one notch (120) is about 20%
        ZoomTo(_targetScale * factor, e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_layer is null) return;
        if (e.ClickCount == 2)
        {
            ToggleActualSize(e.GetPosition(this));
            e.Handled = true;
            return;
        }
        if (CanPan)
        {
            _panning = true;
            _panStart = e.GetPosition(this);
            _panOrigin = _targetOffset;
            CaptureMouse();
            Cursor = Cursors.SizeAll;
            e.Handled = true;
        }
        else DragWindowRequested?.Invoke();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_panning) return;
        _targetOffset = _panOrigin + (e.GetPosition(this) - _panStart);
        ClampTarget();
        // Dragging follows the pointer closely; only the release settles.
        _offset = _offset + (_targetOffset - _offset) * 0.6;
        StartMotion(true);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_panning) return;
        _panning = false;
        ReleaseMouseCapture();
        Cursor = CanPan ? Cursors.Hand : null;
    }

    // ---- animated pictures (GIF, APNG...) ---------------------------------------------------------------------------

    public void Play(AnimationFrames frames)
    {
        StopAnimation();
        _frames = frames;
        _frameIndex = 0;
        _animation = new DispatcherTimer(DispatcherPriority.Render, Dispatcher) { Interval = TimeSpan.FromMilliseconds(frames.DelaysMs[0]) };
        _animation.Tick += NextFrame;
        _animation.Start();
    }

    private void NextFrame(object? sender, EventArgs e)
    {
        if (_frames is null || _layer is null) { StopAnimation(); return; }
        _frameIndex = (_frameIndex + 1) % _frames.Count;
        _layer.Picture.Source = _frames.Frames[_frameIndex];
        _animation!.Interval = TimeSpan.FromMilliseconds(_frames.DelaysMs[_frameIndex]);
    }

    public void SetAnimationPlaying(bool playing)
    {
        if (_animation is null) return;
        if (playing) _animation.Start(); else _animation.Stop();
    }

    private void StopAnimation()
    {
        if (_animation is not null)
        {
            _animation.Stop();
            _animation.Tick -= NextFrame;
            _animation = null;
        }
        _frames = null;
    }
}
