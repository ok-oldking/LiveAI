using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Pets;

namespace LiveAI.App.Controls;

/// <summary>
/// Plays a Codex-format pet. Version 2 sheets also have 16 gaze frames: while idle, the pet
/// looks toward the mouse when it moved recently and is within half a screen.
/// </summary>
public sealed class PetSprite : Control
{
    public static readonly StyledProperty<string?> PetPathProperty = AvaloniaProperty.Register<PetSprite, string?>(nameof(PetPath));
    public static readonly StyledProperty<string> StateProperty = AvaloniaProperty.Register<PetSprite, string>(nameof(State), "idle");
    public static readonly StyledProperty<string> IdleModeProperty = AvaloniaProperty.Register<PetSprite, string>(nameof(IdleMode), "always");
    public static readonly StyledProperty<int> IdleSecondsProperty = AvaloniaProperty.Register<PetSprite, int>(nameof(IdleSeconds), 10);

    private readonly DispatcherTimer _timer;
    private PetInfo? _pet;
    private Bitmap? _sheet;
    private string _animation = "idle";
    private int _frame;
    private double _elapsed;
    private DateTime _lastTick = DateTime.UtcNow;
    private DateTime _idleStarted = DateTime.UtcNow;
    private (int X, int Y) _lastPointer;
    private DateTime _lastPointerMove = DateTime.MinValue;
    private int? _look;

    public PetSprite()
    {
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) => Tick());
    }

    public string? PetPath { get => GetValue(PetPathProperty); set => SetValue(PetPathProperty, value); }
    public string State { get => GetValue(StateProperty); set => SetValue(StateProperty, value); }
    public string IdleMode { get => GetValue(IdleModeProperty); set => SetValue(IdleModeProperty, value); }
    public int IdleSeconds { get => GetValue(IdleSecondsProperty); set => SetValue(IdleSecondsProperty, value); }

    /// <summary>Global mouse position in screen pixels; null when unknown.</summary>
    public Func<(int X, int Y)?>? CursorPosition { get; set; }

    /// <summary>Overrides <see cref="State"/> while the pet is being dragged.</summary>
    public string? DragAnimation { get; set { field = value; Animate(value ?? State); } }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Load();
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PetPathProperty) Load();
        else if (change.Property == StateProperty && DragAnimation is null) Animate(State);
        else if (change.Property == IdleModeProperty || change.Property == IdleSecondsProperty) _idleStarted = DateTime.UtcNow;
    }

    private void Load()
    {
        var path = string.IsNullOrWhiteSpace(PetPath) ? PetCatalog.DefaultPetDirectory : PetPath;
        var pet = PetCatalog.Load(path) ?? PetCatalog.Load(PetCatalog.DefaultPetDirectory);
        if (pet is null) { _pet = null; _sheet = null; InvalidateVisual(); return; }
        try
        {
            var sheet = new Bitmap(pet.SpritesheetPath);
            _sheet?.Dispose();
            (_pet, _sheet) = (pet, sheet);
        }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException)
        {
            Log.Warning($"Could not load pet {pet.SpritesheetPath}: {error.Message}");
        }
        _frame = 0;
        _elapsed = 0;
        InvalidateVisual();
    }

    private void Animate(string animation)
    {
        if (!PetAnimations.All.ContainsKey(animation)) animation = "idle";
        if (animation != _animation)
        {
            _animation = animation;
            _frame = 0;
            _elapsed = 0;
            if (animation == "idle") _idleStarted = DateTime.UtcNow;
        }
        _look = null;
        InvalidateVisual();
    }

    private void Tick()
    {
        if (_pet is null || !IsEffectivelyVisible) return;
        var now = DateTime.UtcNow;
        _elapsed += (now - _lastTick).TotalMilliseconds;
        _lastTick = now;
        var durations = PetAnimations.All[_animation].Durations;
        _elapsed %= durations.Sum();
        while (_elapsed >= durations[_frame])
        {
            _elapsed -= durations[_frame];
            _frame = (_frame + 1) % durations.Length;
        }
        if (_animation == "idle" && (IdleMode == "never" || (IdleMode == "timed" && (now - _idleStarted).TotalSeconds >= IdleSeconds)))
        {
            _frame = 0;
            _elapsed = 0;
        }
        UpdateLook(now);
        InvalidateVisual();
    }

    private void UpdateLook(DateTime now)
    {
        _look = null;
        if (_pet?.SpriteVersion != 2 || _animation != "idle" || CursorPosition?.Invoke() is not { } pointer) return;
        if (pointer != _lastPointer) { _lastPointer = pointer; _lastPointerMove = now; }
        if ((now - _lastPointerMove).TotalSeconds >= 5 || TopLevel.GetTopLevel(this) is not { } top) return;
        var center = this.PointToScreen(new Point(Bounds.Width / 2, Bounds.Height / 2));
        double dx = pointer.X - center.X, dy = pointer.Y - center.Y;
        var distance = Math.Sqrt(dx * dx + dy * dy);
        var screenHeight = top.Screens?.ScreenFromPoint(center)?.Bounds.Height ?? 1080;
        if (distance <= 0 || distance >= screenHeight / 2.0) return;
        var angle = (Math.Atan2(dx, -dy) * 180 / Math.PI + 360) % 360;
        _look = (int)(angle / 22.5 + 0.5) % 16;
    }

    public override void Render(DrawingContext context)
    {
        if (_pet is null || _sheet is null) return;
        var (row, column) = _look is { } look ? (9 + look / 8, look % 8) : (PetAnimations.All[_animation].Row, _frame);
        var source = new Rect(column * PetInfo.FrameWidth, row * PetInfo.FrameHeight, PetInfo.FrameWidth, PetInfo.FrameHeight);
        // Keep the frame's aspect ratio inside our bounds, anchored at the bottom.
        var scale = Math.Min(Bounds.Width / PetInfo.FrameWidth, Bounds.Height / PetInfo.FrameHeight);
        var size = new Size(PetInfo.FrameWidth * scale, PetInfo.FrameHeight * scale);
        var target = new Rect((Bounds.Width - size.Width) / 2, Bounds.Height - size.Height, size.Width, size.Height);
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
            context.DrawImage(_sheet, source, target);
    }
}
