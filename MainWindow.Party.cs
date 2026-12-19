using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.Graphics;

namespace BatteryChecker;

/// <summary>
/// Party mode. The little guy lives inside the toggle. Switch it on and he's
/// pushed out of its side, drops straight down onto the bar and dances on it.
/// Switch it off and he walks back towards it, a ladder grows, he climbs to
/// the top and dives head-first into the knob like it's a pool.
///
/// You can pick him up and drop him anywhere. Over the bar he lands on it.
/// Anywhere else he falls to the bottom of the window, walks to a spot under
/// the bar and ladders back up. Grab him off a ladder and he falls too.
/// The bottom of the window moves when the graphs open or close; whatever he's
/// doing down there, he goes with it (see <see cref="EdgeWillMove"/>).
///
/// One sequence runs at a time (<see cref="_sequence"/>); a grab cancels it.
/// Limbs are storyboards on joint angles; the body moves on the compositor.
/// </summary>
public sealed partial class MainWindow
{
    private const float BodyW = 26, BodyH = 28;

    private CancellationTokenSource? _sequence;   // whatever he's doing right now: dancing, entering, exiting, falling, climbing
    private bool _settingsOpen;
    private bool _held;
    private float _x;                             // where he stands, window coordinates
    private bool _facingLeft;
    private Point _grabOffset;

    private Visual Body => ElementCompositionPreview.GetElementVisual(Dancer);
    private Compositor Compositor => Body.Compositor;
    private bool Busy => _sequence is { IsCancellationRequested: false } && !_dancing;
    private bool _dancing;

    // ------------------------------------------------------------ settings panel (in-window so he can come and go from it)

    /// <summary>The panel shakes its head: a quick side-to-side that dies out, the way a wrong password does.</summary>
    private void ShakeNo()
    {
        var panel = ElementCompositionPreview.GetElementVisual(SettingsPanel);
        var shake = Compositor.CreateScalarKeyFrameAnimation();
        shake.InsertKeyFrame(0.00f, 0f);
        shake.InsertKeyFrame(0.15f, -9f, Smooth);
        shake.InsertKeyFrame(0.35f, 7f, Smooth);
        shake.InsertKeyFrame(0.55f, -5f, Smooth);
        shake.InsertKeyFrame(0.75f, 3f, Smooth);
        shake.InsertKeyFrame(1.00f, 0f, Smooth);
        shake.Duration = TimeSpan.FromMilliseconds(380);
        panel.StartAnimation("Translation.X", shake);
    }

    private void OpenSettings()
    {
        if (_settingsOpen) { CloseSettings(); return; }
        _settingsOpen = true;
        Scrim.Visibility = Visibility.Visible;
        SettingsPanel.Visibility = Visibility.Visible;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, UpdateRegions);
        var panel = ElementCompositionPreview.GetElementVisual(SettingsPanel);
        ElementCompositionPreview.SetIsTranslationEnabled(SettingsPanel, true);
        _ = Play(180, (panel, "Opacity", Scalar(Enter, (0, 0), (1, 1))), (panel, "Translation.Y", Scalar(Enter, (0, -8), (1, 0))));
    }

    /// <summary>He's on his way home (or about to be): the panel is his door, so it stays until he's through it.</summary>
    private bool GoingHome => _exiting || _pendingParty == false;

    private async void CloseSettings()
    {
        if (!_settingsOpen) return;
        if (GoingHome) SettleDancer();   // closing wins: whatever he was doing stops, and he is gone
        _settingsOpen = false;
        Scrim.Visibility = Visibility.Collapsed;
        var panel = ElementCompositionPreview.GetElementVisual(SettingsPanel);
        await Play(160, (panel, "Opacity", Scalar(Exit, (1, 0))), (panel, "Translation.Y", Scalar(Exit, (1, -8))));   // the entrance, backwards
        if (!_settingsOpen) SettingsPanel.Visibility = Visibility.Collapsed;
        UpdateRegions();
    }

    // ------------------------------------------------------------ the toggle

    private bool? _pendingParty;   // toggled mid-sequence: the state wanted once he's finished what he's doing
    private bool _exiting;         // the walk-home-and-climb-in is playing
    private bool Out => Dancer.Visibility == Visibility.Visible;

    /// <summary>A sequence just ended: if the toggle was flipped while it ran, honour where it landed.</summary>
    private void ApplyPending()
    {
        if (_pendingParty is not { } want) return;
        if (Busy || _held) return;   // something newer took over: it keeps the wish and honours it when it finishes (StartDancing does)
        _pendingParty = null;
        if (want != Out) SetParty(want);
    }

    private async void SetParty(bool on, bool animate = true)
    {
        Log($"toggle {(on ? "on" : "off")} busy={Busy} held={_held}");
#if PARTY_STRESS
        _stressToggledAt = DateTime.UtcNow;
        Log("  from: " + string.Join(" < ", new System.Diagnostics.StackTrace().GetFrames().Skip(1).Take(4).Select(f => f.GetMethod()?.Name)));
#endif
        if (Busy || _held)
        {
            // He's mid-fall, mid-climb, mid-exit, or in your hand. The toggle still flips; the change waits its turn.
            Settings.PartyMode = on;
            SlideKnob(on, animate);
            _pendingParty = on;
            return;
        }
        _pendingParty = null;
        Settings.PartyMode = on;
        SlideKnob(on, animate);

        if (!animate)   // restoring at launch: he's already out, no ceremony
        {
            if (on) { Stand(FloorLeft() + 20); Dancer.Visibility = Visibility.Visible; StartDancing(); }
            return;
        }

        var ct = Begin();
        try { if (on) await EnterAsync(ct); else await ExitAsync(ct); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Recover(ex); }
        finally { Done(ct); }
        ApplyPending();
    }

    /// <summary>The queued exit: runs once whatever he was doing has put him back on the bar.</summary>
    private async Task LeaveAsync()
    {
        var ct = Begin();
        try { await ExitAsync(ct); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Recover(ex); }
        finally { Done(ct); }
        ApplyPending();
    }

    /// <summary>A sequence finished on its own: nothing is running now, unless something newer took over.</summary>
    private void Done(CancellationToken ct)
    {
        if (_sequence is not null && _sequence.Token == ct && !_dancing)
            _sequence = null;
    }

    private void SlideKnob(bool on, bool animate) => SlideKnob(PartyKnobSlide, PartyPill, on, animate);

    /// <summary>Our toggle: the blue knob slides along the white pill, which brightens when on.</summary>
    private static void SlideKnob(TranslateTransform knob, Microsoft.UI.Xaml.Controls.Border pill, bool on, bool animate)
    {
        var slide = new DoubleAnimation { To = on ? 18 : 0, Duration = TimeSpan.FromMilliseconds(animate ? 180 : 0), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        Storyboard.SetTarget(slide, knob);
        Storyboard.SetTargetProperty(slide, "X");
        var sb = new Storyboard();
        sb.Children.Add(slide);
        sb.Begin();
        pill.Opacity = on ? 1 : 0.55;
    }

    /// <summary>Something threw mid-sequence: note it, put him somewhere sane, and carry on. Never leave him frozen.</summary>
    private void Recover(Exception ex)
    {
        Log("recover: " + ex.GetType().Name + ": " + ex.Message);
        try
        {
            HideLadder();
            if (Settings.PartyMode) { Stand(Math.Clamp(_x, FloorLeft(), FloorRight())); Dancer.Visibility = Visibility.Visible; StartDancing(); }
            else Dancer.Visibility = Visibility.Collapsed;
        }
        catch (Exception inner) { Log("recover failed: " + inner.Message); }
    }

    private static readonly string PartyLog = Path.Combine(Settings.DataFolder, "party.log");
    private static void Log(string line)
    {
        try { File.AppendAllText(PartyLog, $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}"); } catch { }
    }

    private bool _pausedDancing;

    /// <summary>Window hidden: no point animating. Remember whether he was dancing.</summary>
    private void PauseParty()
    {
        _pausedDancing = _dancing;
        if (_dancing) { Begin(); StandStill(); }
    }

    private void ResumeParty()
    {
        if (_pausedDancing && Settings.PartyMode && !_held) StartDancing();
        _pausedDancing = false;
    }

    /// <summary>Cancel whatever he was doing and start a new sequence.</summary>
    private CancellationToken Begin()
    {
        Log("begin (cancels previous: " + (_sequence is { IsCancellationRequested: false }) + ")");
        _sequence?.Cancel();
        _sequence = new CancellationTokenSource();
        _dancing = false;
        _onGround = false;
        _climbing = false;
        return _sequence.Token;
    }

    // ------------------------------------------------------------ places (window coordinates)

    private Point InRoot(FrameworkElement e) => e.TransformToVisual(Root).TransformPoint(new Point(0, 0));
    private float FloorY() => (float)(InRoot(Bar).Y - BodyH + 1);                  // feet on the bar
    private float FloorLeft() => (float)InRoot(Bar).X;
    /// <summary>The dance floor is the charged part of the bar only: it ends where the fill ends.</summary>
    private float FloorRight()
    {
        double fill = Bar.ActualWidth * (_reading?.Percent ?? 0) / 100;
        return (float)Math.Max(FloorLeft(), InRoot(Bar).X + fill - BodyW);
    }
    private float GroundY() => (float)(Root.ActualHeight - BodyH);                       // feet on the very bottom edge of the window
    private float ExitDoorX() => (float)(InRoot(PartyToggle).X + PartyToggle.ActualWidth - 2);   // the right edge: the way out
    private float DoorY() => (float)(InRoot(PartyToggle).Y + PartyToggle.ActualHeight - BodyH + 2);
    /// <summary>The knob's centre in the off position: the water he dives into.</summary>
    private Vector2 KnobHome()
    {
        var t = InRoot(PartyToggle);
        return new Vector2((float)t.X + 3 + 8, (float)(t.Y + PartyToggle.ActualHeight / 2));
    }
    /// <summary>The top of his ladder, his diving board: a little left of the knob, feet level with its lower half.</summary>
    private float BoardX() => Math.Clamp(KnobHome().X - BodyW / 2 - 34, FloorLeft(), FloorRight());
    private float BoardY() => KnobHome().Y + 5 - BodyH;
    /// <summary>Where he visibly is right now. Stops his body animations first, because a running animation's
    /// stored value is its target, not the frame on screen; stopping leaves the on-screen value behind.</summary>
    private Vector3 Freeze()
    {
        Body.StopAnimation("Translation.X"); Body.StopAnimation("Translation.Y"); Body.StopAnimation("RotationAngleInDegrees"); Body.StopAnimation("Scale");
        return Where();
    }

    private Vector3 Where() => Body.Properties.TryGetVector3("Translation", out var t) == CompositionGetValueStatus.Succeeded ? t : new Vector3(_x, FloorY(), 0);

    private void Stand(float x)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(Dancer, true);
        Body.CenterPoint = new Vector3(BodyW / 2, BodyH, 0);   // pivot at the feet
        Body.Properties.InsertVector3("Translation", new Vector3(x, FloorY(), 0));
        Body.Scale = Vector3.One;
        Body.Opacity = 1;
        Body.RotationAngleInDegrees = 0;
        ResetFigure();
        _x = x;
        _facingLeft = false;
    }

    /// <summary>Undo anything a cancelled sequence can leave half-done on him: folded legs, a sad face, tears, a shrunken body.</summary>
    private void ResetFigure()
    {
        var limbs = LimbVisuals();
        foreach (var leg in new[] { limbs[2], limbs[3] }) { leg.StopAnimation("Scale"); leg.Scale = Vector3.One; }
        foreach (var e in new UIElement[] { SadMouth, TearL, TearR })
        {
            var v = ElementCompositionPreview.GetElementVisual(e);
            v.StopAnimation("Opacity");
            v.Opacity = 0;
        }
        Body.Scale = Vector3.One;
        Body.Opacity = 1;
    }

    /// <summary>He never turns round. He's symmetrical enough to walk either way, and it keeps his arms honest.</summary>
    private void Face(bool left) => _facingLeft = left;

    // ------------------------------------------------------------ picking him up

    private void Dancer_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) return;
        Begin();                                  // stops dancing, entering, exiting, climbing, anything
        _held = true;
        PassthroughFor(RectOf(0, 0, Root.ActualWidth, Root.ActualHeight));
        Dancer.CapturePointer(e.Pointer);
        // Where inside his box the pointer landed, straight from the hit test, so whatever he was doing
        // (dancing, climbing, mid-hop) he stays exactly under the cursor from the first frame.
        var local = e.GetCurrentPoint(Dancer).Position;
        var p = e.GetCurrentPoint(Root).Position;
        Freeze();
        // He's held by his hands: the arms go up and the cursor ends up where they meet, above his head. The grip
        // point slides from where the pointer landed on him to his hands over the same beat as the arms rise.
        _grabFrom = new Point(Math.Clamp(local.X, 0, BodyW), Math.Clamp(local.Y, 0, BodyH));
        _grabOffset = _grabFrom;
        _grabAt = DateTime.UtcNow;
        Body.Properties.InsertVector3("Translation", new Vector3((float)(p.X - _grabOffset.X), (float)(p.Y - _grabOffset.Y), 0));
        ResetFigure();   // grabbed mid-kneel, mid-cry or mid-dive: he's whole again in your hand
        StartSwing(p);                                        // position and tilt both move once per frame from here on
        HideLadder();
        if (!Settings.PartyMode) { Settings.PartyMode = true; SlideKnob(true, true); }   // grabbed mid-exit: he's out again
        _pendingParty = null;
        _ = Limbs(160, 150, -150, 8, -8);                      // arms up, legs dangling
        e.Handled = true;
    }

    private void Dancer_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_held) return;
        var p = e.GetCurrentPoint(Root).Position;
        _hand = new Vector2((float)p.X, (float)p.Y);         // the frame loop moves him; nothing else happens per event
        e.Handled = true;
    }

    private async void Dancer_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_held) return;
        _held = false;
        StopSwing();
        Dancer.ReleasePointerCaptures();
        e.Handled = true;
        var ct = Begin();
        try { await DropAsync(ct); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Recover(ex); }
        finally { Done(ct); }
    }

    /// <summary>Let go: over the bar he lands on it; anywhere else he falls to the bottom and ladders back up.</summary>
    private async Task DropAsync(CancellationToken ct)
    {
        // let go mid-swing: he rights himself about the hand that held him, then the pivot moves to his feet for the landing
        float tilt = Body.RotationAngleInDegrees % 360;
        if (tilt > 180) tilt -= 360; else if (tilt < -180) tilt += 360;
        Body.RotationAngleInDegrees = tilt;
        if (Math.Abs(tilt) > 0.5f)
            await Play(Math.Clamp((int)(Math.Abs(tilt) * 1.6f), 80, 260), (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 0))));
        ct.ThrowIfCancellationRequested();
        var at = Where();
        Body.CenterPoint = new Vector3(BodyW / 2, BodyH, 0);
        bool overBar = at.X >= FloorLeft() - 4 && at.X <= FloorRight() + 4 && at.Y <= FloorY() + 2;
        if (overBar)
        {
            await FallTo(at.X, FloorY(), ct);
            _x = at.X;
            StartDancing();
            return;
        }

        await TumbleAsync(Math.Clamp(at.X, 0, (float)Root.ActualWidth - BodyW), ct);
    }

    /// <summary>Fall to the bottom of the window, walk to a random spot under the charged part, ladder up, dance.</summary>
    private async Task TumbleAsync(float x, CancellationToken ct)
    {
        Body.CenterPoint = new Vector3(BodyW / 2, BodyH, 0);
        _onGround = true;
        _groundAt = GroundY();
        _groundTarget = FloorLeft() + (float)(Random.Shared.NextDouble() * (FloorRight() - FloorLeft()));
        Log($"tumble from x={x:0} to ground y={_groundAt:0}");
        PassthroughFor(FloorStrip(), GroundStrip(_groundAt), RectOf(x - 12, 0, BodyW + 24, Root.ActualHeight));   // the whole column he falls through
        await FallTo(x, _groundAt, ct);
        _x = x;
        await GroundRouteAsync(ct);
    }

    /// <summary>On the ground: walk to the spot he picked under the charged part, ladder up to the bar, dance.</summary>
    private async Task GroundRouteAsync(CancellationToken ct)
    {
        PassthroughFor(FloorStrip(), GroundStrip(_groundAt));
        float target = Math.Clamp(_groundTarget, FloorLeft(), FloorRight());   // the charge may have shrunk since he picked it
        Log($"walk to x={target:0} on ground y={_groundAt:0}");
        await WalkTo(target, _groundAt, ct);
        Log($"climb from y={_groundAt:0} to y={FloorY():0}");
        PassthroughFor(FloorStrip(), GroundStrip(_groundAt), LadderStrip(_groundAt, FloorY()));
        await ClimbAsync(_groundAt, FloorY(), ct);
        Log("on the bar, dancing");
        StartDancing();
    }

    // ------------------------------------------------------------ the ground moves (graphs or stats opening and closing)

    private bool _onGround;        // what he's doing is down at the bottom edge: falling to it, walking along it, laddering up from it
    private float _groundAt;       // the ground that plan was made for
    private float _groundTarget;   // where along it he was heading
    private bool _climbing;        // on a ladder right now
    private bool _edgeMoving;      // the window's bottom edge is mid-slide; the slide said where it will end

    /// <summary>
    /// The bottom edge is about to slide to a new height over <paramref name="ms"/>. If he's down there, he goes with it
    /// from exactly where he is: lifted when the edge rises under him, falling when it drops away, his ladder made
    /// longer or shorter if he's on one. Nothing about the old ground is kept, so no move ever ends in mid-air.
    /// </summary>
    private void EdgeWillMove(int toPx, int ms)
    {
        _edgeMoving = true;
        float ground = (float)(GroundY() + (toPx - _heightPx) * 96.0 / GetDpiForWindow(Hwnd));   // relative: the edge moves by what the height changes by
        if (_onGround && Out && !_held && Math.Abs(ground - _groundAt) > 0.5f) Replan(ground, ms);
    }

    private void EdgeSettled()
    {
        _edgeMoving = false;
        GroundCheck();
    }

    /// <summary>Any other resize (a DPI change, an instant one at launch): if his ground is no longer the window's, catch up.</summary>
    private void GroundCheck()
    {
        if (_edgeMoving || !_onGround || !Out || _held) return;
        if (Math.Abs(GroundY() - _groundAt) > 1) Replan(GroundY(), 0);
    }

    private async void Replan(float ground, int ms)
    {
        bool climbing = _climbing && Ladder.Visibility == Visibility.Visible;
        float target = _groundTarget;
        Log($"ground moves {_groundAt:0} -> {ground:0} ({(climbing ? "on the ladder" : "on the ground")})");
        var ct = Begin();
        try
        {
            _onGround = true;
            _groundAt = ground;
            _groundTarget = target;
            var at = Freeze();
            _x = at.X;
            int lift = Math.Max(ms, 140);
            if (climbing)
            {
                float from = at.Y;
                if (from > ground) { await Lift(ground, lift, ct); from = ground; }   // the edge came up past his feet: it carries him up the ladder
                PassthroughFor(FloorStrip(), GroundStrip(ground), LadderStrip(ground, FloorY()));
                await ClimbAsync(ground, FloorY(), ct, from);                          // same ladder, new bottom, carries on from his rung
                StartDancing();
                return;
            }
            Body.CenterPoint = new Vector3(BodyW / 2, BodyH, 0);
            PassthroughFor(FloorStrip(), GroundStrip(ground), RectOf(at.X - 12, 0, BodyW + 24, Math.Max(ground, at.Y) + BodyH + 4));
            if (at.Y > ground + 0.5f) await Lift(ground, lift, ct);    // rising edge: it picks him up
            else if (at.Y < ground - 1) await FallTo(at.X, ground, ct); // falling edge (or mid-fall): down to where it is now
            await GroundRouteAsync(ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Recover(ex); }
        finally { Done(ct); }
    }

    /// <summary>Carried up by the rising edge, in step with it, straightening up on the way.</summary>
    private async Task Lift(float y, int ms, CancellationToken ct)
    {
        _ = Limbs(ms, 50, -50, 20, -20);
        await Play(ms, (Body, "Translation.Y", Scalar(Enter, (1, y))), (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 0))));
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>Called every reading: if the charge shrank out from under him, he falls off the end.</summary>
    private async void KeepOnChargedBar()
    {
        if (!_dancing || _held || _x <= FloorRight() + 3)
            return;
        var ct = Begin();
        try { await TumbleAsync(_x, ct); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Recover(ex); }
        finally { Done(ct); }
    }

    /// <summary>Gravity: accelerates down to y, limbs flailing, lands with a squash.</summary>
    private async Task FallTo(float x, float y, CancellationToken ct)
    {
        var at = Where();
        float drop = Math.Max(0, y - at.Y);
        int ms = (int)Math.Clamp(Math.Sqrt(drop) * 34, 160, 900);
        Body.Properties.InsertVector3("Translation", new Vector3(x, at.Y, 0));
        var fall = Play(ms,
            (Body, "Translation.Y", Scalar(Accelerate, (1, y - 4))),
            (Body, "RotationAngleInDegrees", Scalar(Smooth, (0.5f, -18), (1, 8))));
        var flail = Task.Run(async () =>
        {
            for (int i = 0; !fall.IsCompleted && i < 12; i++)
                await DispatcherQueue.EnqueueAsync(() => Limbs(110, i % 2 == 0 ? 165 : 110, i % 2 == 0 ? -110 : -165, i % 2 == 0 ? 40 : -10, i % 2 == 0 ? -10 : 40));
        }, ct);
        await fall;
        ct.ThrowIfCancellationRequested();
        // the landing: knees bend to take it, arms come forward, then he straightens up
        _ = Limbs(90, 70, -70, 40, -40);
        await Play(90, (Body, "Translation.Y", Scalar(Smooth, (1, y + 2))), (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 10))));
        _ = Limbs(180, 40, -40, 18, -18);
        await Play(180, (Body, "Translation.Y", Scalar(Smooth, (1, y))), (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 0))));
        ct.ThrowIfCancellationRequested();
    }

    // ------------------------------------------------------------ the entrance

    private async Task EnterAsync(CancellationToken ct)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(Dancer, true);
        Body.CenterPoint = new Vector3(BodyW / 2, BodyH, 0);
        float doorX = ExitDoorX(), doorY = DoorY(), floorY = FloorY();
        float outX = Math.Min(doorX - BodyW / 2 + 6, (float)Root.ActualWidth - BodyW);   // shoved just past the knob; the window edge is the only limit

        // tucked inside the toggle, facing out (right)
        Body.Properties.InsertVector3("Translation", new Vector3(doorX - BodyW / 2 - 10, doorY, 0));
        Body.Scale = new Vector3(0.5f, 0.5f, 1);
        Body.Opacity = 0;
        Body.RotationAngleInDegrees = 0;
        _facingLeft = false;
        Pose(30, -30, 12, -12);
        Dancer.Visibility = Visibility.Visible;

        // shoved out: pops out to the right at full size, tipping, arms thrown up
        _ = Limbs(200, 150, -150, 30, -30);
        await Play(200,
            (Body, "Opacity", Scalar(Enter, (0.3f, 1))),
            (Body, "Scale", Vec(Enter, (1, Vector3.One))),
            (Body, "Translation.X", Scalar(Enter, (1, outX))),
            (Body, "RotationAngleInDegrees", Scalar(Enter, (1, 24))));
        ct.ThrowIfCancellationRequested();

        // then straight down: onto the charged bar if it's under him, otherwise all the way to the bottom
        if (outX >= FloorLeft() - 4 && outX <= FloorRight() + 4)
        {
            await FallTo(outX, floorY, ct);
            _x = outX;
            StartDancing();
        }
        else
        {
            await TumbleAsync(outX, ct);
        }
    }

    // ------------------------------------------------------------ the exit

    private async Task ExitAsync(CancellationToken ct)
    {
        _exiting = true;
        try { await ExitCoreAsync(ct); }
        finally { _exiting = false; }
    }

    private async Task ExitCoreAsync(CancellationToken ct)
    {
        StandStill();
        float boardX = BoardX(), floorY = FloorY(), boardY = BoardY();
        await WalkTo(boardX, floorY, ct);
        Face(false);
        await ClimbAsync(floorY, boardY, ct);
        await DiveAsync(ct);
        Dancer.Visibility = Visibility.Collapsed;
        PassthroughFor();
    }

    /// <summary>
    /// Off the top of the ladder and head-first into the knob, like a dive into a pool: a look, a wind-up, a spring
    /// with the arms sweeping overhead, an arc that turns him head-down, and he slips into it without a ripple.
    /// The further the ladder had to stand from the toggle, the bigger the wind-up and the higher the arc.
    /// </summary>
    private async Task DiveAsync(CancellationToken ct)
    {
        var knob = KnobHome();
        var at = Where();
        // Pivot about his middle for the flight so he turns about it. Upright and full-size, moving the pivot moves nothing on screen.
        Body.RotationAngleInDegrees = 0;
        Body.Scale = Vector3.One;
        Body.CenterPoint = new Vector3(BodyW / 2, BodyH / 2, 0);
        float startX = at.X, startY = at.Y;
        float endX = knob.X - BodyW / 2, endY = knob.Y - BodyH / 2;   // his middle on the knob's middle
        float dx = Math.Max(0, endX - startX);
        float peak = Math.Min(startY, endY) - Math.Clamp(12 + dx * 0.08f, 12, 30);

        // 1. toes to the edge, a look down at the water
        _ = Limbs(240, 70, -70, 6, -6);
        await Play(240, (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 8))));
        await Task.Delay(160, ct);

        // 2. the wind-up: knees bend, arms swing back, a lean back
        int windMs = (int)Math.Clamp(260 + dx * 2, 260, 600);
        _ = Limbs(windMs, -60, 60, 36, -36);
        await Play(windMs,
            (Body, "Translation.Y", Scalar(Smooth, (1, startY + 3))),
            (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, -8))));
        ct.ThrowIfCancellationRequested();

        // 3. the spring: arms sweep overhead together, legs snap straight and together; the ladder, let go of, falls away
        var drop = DropLadder();
        int flyMs = (int)Math.Clamp(440 + dx * 2.2f, 440, 820);
        _ = Limbs(170, 176, -176, 3, -3);
        var y = Compositor.CreateScalarKeyFrameAnimation();
        y.InsertKeyFrame(0.42f, peak, Enter);       // rising, slowing to the top
        y.InsertKeyFrame(1f, endY, Accelerate);     // then dropping, faster and faster
        await Play(flyMs,
            (Body, "Translation.X", Scalar(Linear, (1, endX))),
            (Body, "Translation.Y", y),
            (Body, "RotationAngleInDegrees", Scalar(Smooth, (0.42f, 90), (1, 160))),   // flat at the top of the arc, head-down at the end
            (Body, "Scale", Vec(Accelerate, (0.7f, Vector3.One), (1, new Vector3(0.3f, 0.3f, 1)))),
            (Body, "Opacity", Scalar(Linear, (0.82f, 1), (1, 0))));
        ct.ThrowIfCancellationRequested();

        // 4. in: he's gone into the knob, and the ladder, let go of, finishes falling
        Dancer.Visibility = Visibility.Collapsed;
        Body.CenterPoint = new Vector3(BodyW / 2, BodyH, 0);
        Body.RotationAngleInDegrees = 0;
        Body.Scale = Vector3.One;
        await drop;
    }

    /// <summary>Stop mid-move and stand still where he is.</summary>
    private void StandStill()
    {
        var at = Freeze();
        _x = at.X;
        Body.Properties.InsertVector3("Translation", new Vector3(at.X, FloorY(), 0));
        Body.RotationAngleInDegrees = 0;
        Body.Scale = Vector3.One;
    }

    /// <summary>Walk along a floor to x: legs and arms swing in step, a little hop per stride.</summary>
    private async Task WalkTo(float x, float floorY, CancellationToken ct)
    {
        Face(x < _x);
        int strideMs = 170;
        int strides = Math.Max(2, (int)(Math.Abs(x - _x) / 14));
        var hops = new List<(float, float)>();
        for (int i = 0; i < strides; i++)
        {
            hops.Add(((i + 0.5f) / strides, floorY - 3));
            hops.Add(((i + 1f) / strides, floorY));
        }
        var walk = Play(strides * strideMs,
            (Body, "Translation.X", Scalar(Linear, (1, x))),
            (Body, "Translation.Y", Scalar(Linear, hops.ToArray())));
        for (int i = 0; i < strides; i++)
            await Step(strideMs, ct, i % 2 == 0 ? -25 : 25, i % 2 == 0 ? 25 : -25, i % 2 == 0 ? 28 : -28, i % 2 == 0 ? -28 : 28);
        await walk;
        ct.ThrowIfCancellationRequested();
        _x = x;
    }

    /// <summary>
    /// A ladder grows from his feet up to the higher floor; he climbs it hand over hand. Given <paramref name="from"/>, he's
    /// already on it at that height: the ladder is redrawn to the new bottom without growing again, and he climbs on from there.
    /// </summary>
    private async Task ClimbAsync(float fromY, float toY, CancellationToken ct, float? from = null)
    {
        _climbing = true;
        float top = toY + BodyH - 3, bottom = fromY + BodyH;
        Ladder.Data = LadderPath(_x + 5, _x + BodyW - 5, top, bottom);
        var ladder = ElementCompositionPreview.GetElementVisual(Ladder);
        ladder.StopAnimation("Translation.Y"); ladder.StopAnimation("RotationAngleInDegrees"); ladder.StopAnimation("Scale");
        ladder.Properties.InsertVector3("Translation", Vector3.Zero);
        ladder.RotationAngleInDegrees = 0;
        ladder.CenterPoint = new Vector3(_x + BodyW / 2, bottom, 0);
        ladder.Opacity = 1;
        Ladder.Visibility = Visibility.Visible;
        if (from is null)
        {
            ladder.Scale = new Vector3(1, 0, 1);
            _ = Limbs(180, 150, -20, 10, -10);   // reaches up for the first rung while it grows
            await Play(180, (ladder, "Scale", Vec(Enter, (1, Vector3.One))));
            ct.ThrowIfCancellationRequested();
        }
        else ladder.Scale = Vector3.One;

        float startY = from ?? fromY;
        int rungs = Math.Max(from is null ? 3 : 1, (int)Math.Round((startY - toY) / 9));
        int rungMs = 150;
        var climb = Play(rungs * rungMs, (Body, "Translation.Y", Scalar(Linear, (1, toY))));
        for (int i = 0; i < rungs; i++)
            await Step(rungMs, ct, i % 2 == 0 ? 165 : 120, i % 2 == 0 ? -120 : -165, i % 2 == 0 ? 35 : 5, i % 2 == 0 ? -5 : -35);
        await climb;
        ct.ThrowIfCancellationRequested();
    }

    private void HideLadder()
    {
        var ladder = ElementCompositionPreview.GetElementVisual(Ladder);
        ladder.StopAnimation("Scale");
        ladder.StopAnimation("Translation.Y");
        ladder.StopAnimation("RotationAngleInDegrees");
        ladder.Properties.InsertVector3("Translation", Vector3.Zero);
        ladder.RotationAngleInDegrees = 0;
        Ladder.Visibility = Visibility.Collapsed;
    }

    /// <summary>Nobody's holding it now: the ladder tips a little and falls away past the bottom of the window.</summary>
    private async Task DropLadder()
    {
        var ladder = ElementCompositionPreview.GetElementVisual(Ladder);
        ElementCompositionPreview.SetIsTranslationEnabled(Ladder, true);
        float travel = (float)Root.ActualHeight + 40;
        var fall = Compositor.CreateScalarKeyFrameAnimation();
        fall.InsertKeyFrame(1f, travel, Accelerate);
        fall.Duration = TimeSpan.FromMilliseconds(700);
        fall.DelayTime = TimeSpan.FromMilliseconds(120);   // a beat: it stands on its own for a moment first
        var tip = Compositor.CreateScalarKeyFrameAnimation();
        tip.InsertKeyFrame(1f, 9f, Smooth);
        tip.Duration = TimeSpan.FromMilliseconds(820);
        var done = new TaskCompletionSource();
        var batch = Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        ladder.StartAnimation("Translation.Y", fall);
        ladder.StartAnimation("RotationAngleInDegrees", tip);
        batch.Completed += (_, _) => done.TrySetResult();
        batch.End();
        await done.Task;
        if (ladder.Properties.TryGetVector3("Translation", out var t) == CompositionGetValueStatus.Succeeded && t.Y >= travel - 1)
            HideLadder();   // it's gone; unless a newer ladder has been put up meanwhile
    }

    private static Geometry LadderPath(float left, float right, float top, float bottom)
    {
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        var d = new System.Text.StringBuilder(string.Create(ci, $"M{left},{top} L{left},{bottom} M{right},{top} L{right},{bottom}"));
        for (float y = bottom - 6; y > top + 2; y -= 9)
            d.Append(string.Create(ci, $" M{left},{y} L{right},{y}"));
        return (Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Geometry), d.ToString());
    }

    // ------------------------------------------------------------ feelings about the cable

    /// <summary>Unplugged: he drops to his knees and sobs for three seconds. Plugged in: he can't contain himself. Then back to dancing.</summary>
    private async void ReactToPlug(bool pluggedIn)
    {
        if (!_dancing || _held) return;
        var ct = Begin();
        try
        {
            StandStill();
            if (pluggedIn) await JoyAsync(ct); else await DespairAsync(ct);
            StartDancing();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Recover(ex); }
    }

    private async Task DespairAsync(CancellationToken ct)
    {
        float floorY = FloorY();
        var mouth = ElementCompositionPreview.GetElementVisual(SadMouth);
        Body.RotationAngleInDegrees = 0;   // square to the screen the whole way through

        // 1. the news lands: arms drop, face falls
        _ = Limbs(280, 0, 0, 10, -10);
        mouth.Opacity = 1;
        await Task.Delay(280, ct);

        // 2. collapses onto his knees: the legs fold under him (seen from the front they foreshorten), the body drops
        _ = Limbs(300, 25, -25, 6, -6);
        var fold = Kneel(true, 300);
        await Play(300, (Body, "Translation.Y", Scalar(Accelerate, (1, floorY + 8))));
        await fold;
        ct.ThrowIfCancellationRequested();

        // 3. crying: hands to his face, shoulders heaving, tears streaming, for three seconds
        _ = Limbs(240, 172, -172, 6, -6);
        var tears = Tears(ct);
        var sobStart = DateTime.UtcNow;
        while ((DateTime.UtcNow - sobStart).TotalMilliseconds < 3000)
        {
            ct.ThrowIfCancellationRequested();
            await Play(220, (Body, "Translation.Y", Scalar(Smooth, (1, floorY + 10))));
            await Play(260, (Body, "Translation.Y", Scalar(Smooth, (1, floorY + 8))));
        }
        await tears;

        // 4. a wipe of the eyes, back up on his feet, and on with the show
        mouth.Opacity = 0;
        _ = Limbs(320, 170, -30, 14, -14);
        var unfold = Kneel(false, 320);
        await Play(320, (Body, "Translation.Y", Scalar(Smooth, (1, floorY))));
        await unfold;
        await Limbs(200, 40, -40, 18, -18);
    }

    /// <summary>Kneeling, seen from the front: the legs fold under him, so they shorten to a third and the hips come down.</summary>
    private Task Kneel(bool down, int ms)
    {
        var legs = LimbVisuals();
        var done = new TaskCompletionSource();
        var batch = Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        foreach (var leg in new[] { legs[2], legs[3] })
        {
            var a = Compositor.CreateVector3KeyFrameAnimation();
            a.InsertKeyFrame(1f, new Vector3(1, down ? 0.3f : 1f, 1), Smooth);
            a.Duration = TimeSpan.FromMilliseconds(ms);
            leg.StartAnimation("Scale", a);
        }
        batch.Completed += (_, _) => done.TrySetResult();
        batch.End();
        return done.Task;
    }

    /// <summary>Tears: two drops that fall from his face and fade, over and over, for three seconds.</summary>
    private async Task Tears(CancellationToken ct)
    {
        var left = ElementCompositionPreview.GetElementVisual(TearL);
        var right = ElementCompositionPreview.GetElementVisual(TearR);
        ElementCompositionPreview.SetIsTranslationEnabled(TearL, true);
        ElementCompositionPreview.SetIsTranslationEnabled(TearR, true);
        var start = DateTime.UtcNow;
        try
        {
            while ((DateTime.UtcNow - start).TotalMilliseconds < 3000)
            {
                foreach (var tear in new[] { left, right })
                {
                    ct.ThrowIfCancellationRequested();
                    tear.Opacity = 1;
                    tear.Properties.InsertVector3("Translation", Vector3.Zero);
                    var fall = Compositor.CreateScalarKeyFrameAnimation();
                    fall.InsertKeyFrame(1f, 14f, Accelerate);
                    fall.Duration = TimeSpan.FromMilliseconds(520);
                    var fade = Compositor.CreateScalarKeyFrameAnimation();
                    fade.InsertKeyFrame(0.6f, 1f);
                    fade.InsertKeyFrame(1f, 0f);
                    fade.Duration = TimeSpan.FromMilliseconds(520);
                    tear.StartAnimation("Translation.Y", fall);
                    tear.StartAnimation("Opacity", fade);
                    await Task.Delay(300, ct);
                }
            }
        }
        finally
        {
            left.Opacity = 0;
            right.Opacity = 0;
        }
    }

    private async Task JoyAsync(CancellationToken ct)
    {
        float floorY = FloorY();
        // a double take, then three big jumps with arms flung up, then a happy little shake
        _ = Limbs(150, 30, -30, 18, -18);
        await Play(150, (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, -8))));
        for (int i = 0; i < 3; i++)
        {
            ct.ThrowIfCancellationRequested();
            _ = Limbs(120, 60, -60, 50, -50);                                   // crouch
            await Play(120, (Body, "Translation.Y", Scalar(Smooth, (1, floorY + 4))), (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 0))));
            _ = Limbs(260, 170, -170, 35, -35);                                  // up!
            await Play(260, (Body, "Translation.Y", Scalar(Enter, (1, floorY - 22 - i * 3))));
            _ = Limbs(200, 150, -150, 20, -20);
            await Play(200, (Body, "Translation.Y", Scalar(Accelerate, (1, floorY))));
        }
        _ = Limbs(160, 165, -165, 18, -18);
        for (int i = 0; i < 6; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Play(70, (Body, "RotationAngleInDegrees", Scalar(Linear, (1, i % 2 == 0 ? 10 : -10))));
        }
        _ = Limbs(200, 40, -40, 18, -18);
        await Play(200, (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 0))));
    }

    // ------------------------------------------------------------ dancing: routines, picked at random, back to back

    /// <summary>Where the pointer must reach him: a band over the bar while dancing, the bottom band on the ground, the ladder while climbing.</summary>
    private void PassthroughFor(params RectInt32[] strips)
    {
        _extraPassthrough.Clear();
        _extraPassthrough.AddRange(strips);
        UpdateRegions();
    }
    private RectInt32 FloorStrip() => RectOf(FloorLeft(), FloorY() - 30, Bar.ActualWidth, BodyH + 32);
    private RectInt32 GroundStrip(float ground) => RectOf(0, ground - 30, Root.ActualWidth, BodyH + 30);
    private RectInt32 LadderStrip(float fromY, float toY) => RectOf(_x - 12, Math.Min(fromY, toY) - 4, BodyW + 24, Math.Abs(fromY - toY) + BodyH + 8);

    private void StartDancing()
    {
        PassthroughFor(FloorStrip());
        if (_pendingParty == false)
        {
            _pendingParty = null;
            _ = LeaveAsync();
            return;
        }
        _pendingParty = null;   // wanted out, and he is
        var ct = Begin();
        _dancing = true;
        if (Ladder.Visibility == Visibility.Visible) _ = DropLadder();
        _ = DanceLoopAsync(ct);
    }

    private async Task DanceLoopAsync(CancellationToken ct)
    {
        var rng = Random.Shared;
        // Everyday moves come up often, showpieces now and then; never the same move twice within three.
        (Func<CancellationToken, Task> Move, int Weight)[] moves =
        [
            (Groove, 4), (Moonwalk, 3), (Robot, 2), (JumpingJacks, 1), (Twist, 2), (RunningMan, 2), (Shimmy, 2), (Bow, 1),
            (Floss, 2), (Sprinkler, 2), (Disco, 2), (Spin, 2), (CanCan, 1), (RaiseTheRoof, 2), (Sway, 2), (Splits, 1),
            (ClapHop, 2), (Grapevine, 2), (Dab, 1),
        ];
        int total = moves.Sum(m => m.Weight);
        int last = -1, before = -1;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int pick;
                do
                {
                    int r = rng.Next(total);
                    pick = 0;
                    while (r >= moves[pick].Weight) { r -= moves[pick].Weight; pick++; }
                }
                while (pick == last || pick == before);
                before = last;
                last = pick;
                await moves[pick].Move(ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Recover(ex); }
    }

    /// <summary>Idle groove: a few beats of shuffling, hopping and leaning, arms doing their thing.</summary>
    private async Task Groove(CancellationToken ct)
    {
        var rng = Random.Shared;
        int beats = rng.Next(3, 6);
        for (int i = 0; i < beats; i++)
        {
            ct.ThrowIfCancellationRequested();
            float floorY = FloorY();
            int ms = rng.Next(340, 540);
            float target = (float)Math.Clamp(_x + rng.Next(-30, 31), FloorLeft(), FloorRight());
            if (Math.Abs(target - _x) > 14) Face(target < _x);   // small shuffles don't turn him round
            _x = target;
            float height = rng.Next(3, 8);
            float lean = rng.Next(6, 16) * (i % 2 == 0 ? 1 : -1);
            _ = i % 2 == 0 ? Limbs(ms, 150, -40, 22, -12) : Limbs(ms, 40, -150, 12, -22);
            await Play(ms,
                (Body, "Translation.X", Scalar(Smooth, (1, target))),
                (Body, "Translation.Y", Scalar(Smooth, (0.5f, floorY - height), (1, floorY))),
                (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, lean))));
        }
    }

    /// <summary>Moonwalk: faces one way, glides the other, feet shuffling, leaning back.</summary>
    private async Task Moonwalk(CancellationToken ct)
    {
        float left = FloorLeft(), right = FloorRight();
        bool glideLeft = _x > (left + right) / 2;
        float target = glideLeft ? Math.Max(left, _x - 90) : Math.Min(right, _x + 90);
        Face(!glideLeft);
        var glide = Play(1400,
            (Body, "Translation.X", Scalar(Linear, (1, target))),
            (Body, "RotationAngleInDegrees", Scalar(Smooth, (0.15f, glideLeft ? 12 : -12), (0.9f, glideLeft ? 12 : -12), (1, 0))));
        for (int i = 0; i < 7; i++)
            await Step(200, ct, 20, -30, i % 2 == 0 ? 30 : -6, i % 2 == 0 ? -6 : 30);
        await glide;
        _x = target;
    }

    /// <summary>The robot: sharp poses with holds, no easing, arms at right angles.</summary>
    private async Task Robot(CancellationToken ct)
    {
        (double, double, double, double)[] poses = [(90, -90, 0, 0), (90, -170, 0, 0), (170, -170, 0, 0), (170, -90, 0, 0), (90, -90, 0, 0), (40, -40, 15, -15)];
        foreach (var (al, ar, ll, lr) in poses)
        {
            ct.ThrowIfCancellationRequested();
            await Limbs(90, al, ar, ll, lr, jerky: true);
            await Play(140, (Body, "RotationAngleInDegrees", Scalar(Linear, (1, Body.RotationAngleInDegrees == 0 ? 4 : 0))));
        }
    }

    /// <summary>Jumping jacks: arms and legs out on the way up, in on the way down.</summary>
    private async Task JumpingJacks(CancellationToken ct)
    {
        float floorY = FloorY();
        for (int i = 0; i < 3; i++)
        {
            ct.ThrowIfCancellationRequested();
            _ = Limbs(220, 165, -165, 38, -38);
            await Play(220, (Body, "Translation.Y", Scalar(Enter, (1, floorY - 12))));
            _ = Limbs(220, 20, -20, 6, -6);
            await Play(220, (Body, "Translation.Y", Scalar(Accelerate, (1, floorY))));
        }
    }

    /// <summary>The twist: feet planted, hips and shoulders swivel side to side, arms loose, sinking lower each time.</summary>
    private async Task Twist(CancellationToken ct)
    {
        float floorY = FloorY();
        for (int i = 0; i < 6; i++)
        {
            ct.ThrowIfCancellationRequested();
            bool left = i % 2 == 0;
            float sink = Math.Min(4, i * 0.8f);
            _ = Limbs(200, left ? 100 : 40, left ? -40 : -100, left ? 30 : -6, left ? 6 : -30);
            await Play(200,
                (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, left ? -8 : 8))),
                (Body, "Translation.Y", Scalar(Smooth, (1, floorY + sink))));
        }
        _ = Limbs(220, 40, -40, 18, -18);
        await Play(220, (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 0))), (Body, "Translation.Y", Scalar(Smooth, (1, floorY))));
    }

    /// <summary>Running man: fast alternating knees, tiny shuffles, arms pumping.</summary>
    private async Task RunningMan(CancellationToken ct)
    {
        float floorY = FloorY();
        for (int i = 0; i < 8; i++)
        {
            ct.ThrowIfCancellationRequested();
            float shuffle = (float)Math.Clamp(_x + (i % 2 == 0 ? 5 : -5), FloorLeft(), FloorRight());
            _ = Limbs(130, i % 2 == 0 ? -50 : 60, i % 2 == 0 ? 60 : -50, i % 2 == 0 ? 55 : -10, i % 2 == 0 ? -10 : 55);
            await Play(130,
                (Body, "Translation.Y", Scalar(Smooth, (0.5f, floorY - 4), (1, floorY))),
                (Body, "Translation.X", Scalar(Smooth, (1, shuffle))));
        }
    }

    /// <summary>Shimmy: a rapid wiggle, arms half up.</summary>
    private async Task Shimmy(CancellationToken ct)
    {
        _ = Limbs(200, 110, -110, 14, -14);
        for (int i = 0; i < 8; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Play(80, (Body, "RotationAngleInDegrees", Scalar(Linear, (1, i % 2 == 0 ? 9 : -9))));
        }
        await Play(120, (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 0))));
    }

    /// <summary>A bow to the audience.</summary>
    private async Task Bow(CancellationToken ct)
    {
        float dir = _facingLeft ? -1 : 1;
        _ = Limbs(320, 60, -20, 4, -4);
        await Play(320, (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 38 * dir))));
        await Task.Delay(260, ct);
        _ = Limbs(320, 40, -40, 18, -18);
        await Play(320, (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 0))));
    }

    // Angles, for reading the moves: an arm or leg at 0 hangs straight down. The left limb's positive angles swing it out
    // to the left and up (90 is straight out, 180 straight up); the right limb's negative angles do the same on the right.

    /// <summary>The floss: both arms swing to one side while the hips swing to the other, fast, back and forth.</summary>
    private async Task Floss(CancellationToken ct)
    {
        float floorY = FloorY(), x = _x;
        for (int i = 0; i < 10; i++)
        {
            ct.ThrowIfCancellationRequested();
            bool left = i % 2 == 0;
            float hips = (float)Math.Clamp(x + (left ? 2 : -2), FloorLeft(), FloorRight());
            _ = Limbs(160, left ? 55 : -25, left ? 25 : -55, left ? -8 : 8, left ? -8 : 8);
            await Play(160,
                (Body, "Translation.X", Scalar(Smooth, (1, hips))),
                (Body, "Translation.Y", Scalar(Smooth, (0.5f, floorY + 1), (1, floorY))),
                (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, left ? 5 : -5))));
        }
        _ = Limbs(200, 35, -35, 18, -18);
        await Play(200, (Body, "Translation.X", Scalar(Smooth, (1, x))), (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 0))));
        _x = x;
    }

    /// <summary>The sprinkler: one hand behind the head, the other arm out, ticking round in little jerks, then a sweep back.</summary>
    private async Task Sprinkler(CancellationToken ct)
    {
        float floorY = FloorY();
        for (int round = 0; round < 2; round++)
        {
            _ = Limbs(160, 165, -90, 14, -14, jerky: true);
            for (int i = 1; i <= 4; i++)
            {
                ct.ThrowIfCancellationRequested();
                await Play(70,
                    (Body, "RotationAngleInDegrees", Scalar(Linear, (1, -4f * i))),
                    (Body, "Translation.Y", Scalar(Linear, (0.5f, floorY - 2), (1, floorY))));
                await Task.Delay(90, ct);
            }
            _ = Limbs(360, 165, -70, 14, -14);
            await Play(360, (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 6))));
        }
        _ = Limbs(220, 35, -35, 18, -18);
        await Play(220, (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 0))));
    }

    /// <summary>Disco: one hand on the hip, the other points up to the corner, then down across the body, hips popping.</summary>
    private async Task Disco(CancellationToken ct)
    {
        float floorY = FloorY();
        for (int i = 0; i < 4; i++)
        {
            ct.ThrowIfCancellationRequested();
            _ = Limbs(200, 20, -150, 10, -22);   // up
            await Play(200, (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 6))), (Body, "Translation.Y", Scalar(Smooth, (1, floorY - 1))));
            await Task.Delay(120, ct);
            _ = Limbs(200, 20, 40, 22, -10);     // down and across
            await Play(200, (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, -5))), (Body, "Translation.Y", Scalar(Smooth, (1, floorY + 1))));
            await Task.Delay(80, ct);
        }
        _ = Limbs(220, 35, -35, 18, -18);
        await Play(220, (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 0))), (Body, "Translation.Y", Scalar(Smooth, (1, floorY))));
    }

    /// <summary>A spin on the spot: up on his toes, arms up, and he turns round twice (he narrows to edge-on and back).</summary>
    private async Task Spin(CancellationToken ct)
    {
        float floorY = FloorY();
        _ = Limbs(200, 165, -165, 4, -4);
        await Play(200, (Body, "Translation.Y", Scalar(Smooth, (1, floorY - 2))));
        for (int i = 0; i < 2; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Play(300, (Body, "Scale", Vec(Smooth, (0.5f, new Vector3(0.12f, 1, 1)), (1, Vector3.One))));
        }
        _ = Limbs(240, 90, -90, 22, -22);   // ta-da
        await Play(240, (Body, "Translation.Y", Scalar(Smooth, (0.4f, floorY + 2), (1, floorY))));
        await Task.Delay(220, ct);
    }

    /// <summary>The can-can: hands on hips, high kicks, left and right, a hop on every one.</summary>
    private async Task CanCan(CancellationToken ct)
    {
        float floorY = FloorY();
        for (int i = 0; i < 6; i++)
        {
            ct.ThrowIfCancellationRequested();
            bool left = i % 2 == 0;
            _ = Limbs(170, 25, -25, left ? 85 : -4, left ? 4 : -85);
            await Play(170, (Body, "Translation.Y", Scalar(Smooth, (0.4f, floorY - 4), (1, floorY))), (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, left ? 4 : -4))));
            _ = Limbs(130, 25, -25, 10, -10);
            await Task.Delay(130, ct);
        }
        _ = Limbs(200, 35, -35, 18, -18);
        await Play(200, (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 0))));
    }

    /// <summary>Raise the roof: palms up, pushing at the ceiling on the beat, knees bouncing.</summary>
    private async Task RaiseTheRoof(CancellationToken ct)
    {
        float floorY = FloorY();
        for (int i = 0; i < 6; i++)
        {
            ct.ThrowIfCancellationRequested();
            _ = Limbs(120, 176, -176, 14, -14, jerky: true);   // push
            await Play(120, (Body, "Translation.Y", Scalar(Smooth, (1, floorY - 3))));
            _ = Limbs(130, 135, -135, 26, -26);                // drop back
            await Play(130, (Body, "Translation.Y", Scalar(Smooth, (1, floorY + 1))));
        }
        _ = Limbs(220, 35, -35, 18, -18);
        await Play(220, (Body, "Translation.Y", Scalar(Smooth, (1, floorY))));
    }

    /// <summary>The concert sway: both arms up and waving, the whole body swaying slow and wide, side to side.</summary>
    private async Task Sway(CancellationToken ct)
    {
        for (int i = 0; i < 5; i++)
        {
            ct.ThrowIfCancellationRequested();
            bool left = i % 2 == 0;
            _ = Limbs(520, left ? 170 : 150, left ? -150 : -170, 10, -10);
            await Play(520, (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, left ? -12 : 12))));
        }
        _ = Limbs(300, 35, -35, 18, -18);
        await Play(300, (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 0))));
    }

    /// <summary>The splits: legs slide out flat, he drops onto the bar, arms up for the applause, then springs back up.</summary>
    private async Task Splits(CancellationToken ct)
    {
        float floorY = FloorY();
        // a leg is 11 px from hip to foot; out at 80 degrees the feet rise to just below the hips, so the body drops 9 px to keep them on the bar
        _ = Limbs(360, 60, -60, 80, -80);
        await Play(360, (Body, "Translation.Y", Scalar(Smooth, (1, floorY + 9))), (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 0))));
        ct.ThrowIfCancellationRequested();
        _ = Limbs(220, 170, -170, 80, -80);
        await Task.Delay(620, ct);
        _ = Limbs(260, 40, -40, 18, -18);
        await Play(260, (Body, "Translation.Y", Scalar(Enter, (0.6f, floorY - 4), (1, floorY))));
    }

    /// <summary>Clap and hop: hop to the side with the arms open, clap overhead on landing.</summary>
    private async Task ClapHop(CancellationToken ct)
    {
        float floorY = FloorY();
        for (int i = 0; i < 4; i++)
        {
            ct.ThrowIfCancellationRequested();
            float x = (float)Math.Clamp(_x + (i % 2 == 0 ? 8 : -8), FloorLeft(), FloorRight());
            _ = Limbs(180, 115, -115, 26, -26);
            await Play(180, (Body, "Translation.X", Scalar(Smooth, (1, x))), (Body, "Translation.Y", Scalar(Enter, (1, floorY - 8))));
            _ = Limbs(130, 178, -178, 10, -10);   // clap
            await Play(130, (Body, "Translation.Y", Scalar(Accelerate, (1, floorY))));
            _x = x;
            await Task.Delay(90, ct);
        }
        _ = Limbs(200, 35, -35, 18, -18);
        await Task.Delay(200, ct);
    }

    /// <summary>The grapevine: travels sideways, the back foot crossing behind on every other step, arms swinging along.</summary>
    private async Task Grapevine(CancellationToken ct)
    {
        float floorY = FloorY(), left = FloorLeft(), right = FloorRight();
        float dir = _x - left > right - _x ? -1 : 1;   // towards the roomier side
        for (int i = 0; i < 6; i++)
        {
            ct.ThrowIfCancellationRequested();
            bool open = i % 2 == 0;
            float x = (float)Math.Clamp(_x + dir * 9, left, right);
            _ = Limbs(180, open ? 70 : 20, open ? -70 : -20, open ? 22 : -14, open ? -22 : 14);
            await Play(180,
                (Body, "Translation.X", Scalar(Smooth, (1, x))),
                (Body, "Translation.Y", Scalar(Smooth, (0.5f, floorY - 2), (1, floorY))),
                (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, dir * (open ? 4 : 1)))));
            _x = x;
        }
        _ = Limbs(160, 100, -100, 18, -18);   // a tap and a flourish
        await Play(160, (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 0))));
        _ = Limbs(220, 35, -35, 18, -18);
        await Task.Delay(220, ct);
    }

    /// <summary>The dab: head ducks into one elbow, the other arm flung out high. Held a beat, then back.</summary>
    private async Task Dab(CancellationToken ct)
    {
        bool left = Random.Shared.Next(2) == 0;
        _ = Limbs(140, left ? 130 : -70, left ? 70 : -130, 14, -14, jerky: true);
        await Play(140, (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, left ? -12 : 12))));
        await Task.Delay(520, ct);
        _ = Limbs(260, 35, -35, 18, -18);
        await Play(260, (Body, "RotationAngleInDegrees", Scalar(Smooth, (1, 0))));
    }

    // ------------------------------------------------------------ limbs (compositor rotations about the joints)

    private Visual[]? _limbs;
    private static readonly Vector3[] Joints = [new(13, 9, 0), new(13, 9, 0), new(13, 17, 0), new(13, 17, 0)];   // shoulders, hips

    /// <summary>The four limb visuals, pivoted at their joints. Composition hands off from the current angle, so no snapping.</summary>
    private Visual[] LimbVisuals()
    {
        if (_limbs is null)
        {
            _limbs = [ElementCompositionPreview.GetElementVisual(ArmL), ElementCompositionPreview.GetElementVisual(ArmR), ElementCompositionPreview.GetElementVisual(LegL), ElementCompositionPreview.GetElementVisual(LegR)];
            for (int i = 0; i < 4; i++) _limbs[i].CenterPoint = Joints[i];
            Pose(35, -35, 18, -18);
        }
        return _limbs;
    }

    private void Pose(double armL, double armR, double legL, double legR)
    {
        var limbs = LimbVisuals();
        double[] angles = [armL, armR, legL, legR];
        for (int i = 0; i < 4; i++)
        {
            limbs[i].StopAnimation("RotationAngleInDegrees");
            limbs[i].RotationAngleInDegrees = (float)angles[i];
        }
    }

    /// <summary>One timed step of a limb cycle: start the pose and wait exactly its duration.</summary>
    private async Task Step(int ms, CancellationToken ct, double armL, double armR, double legL, double legR)
    {
        ct.ThrowIfCancellationRequested();
        _ = Limbs(ms, armL, armR, legL, legR);
        await Task.Delay(ms, ct);
    }

    private Task Limbs(int ms, double armL, double armR, double legL, double legR, bool jerky = false)
    {
        var limbs = LimbVisuals();
        double[] angles = [armL, armR, legL, legR];
        var ease = jerky ? Linear : Smooth;
        var done = new TaskCompletionSource();
        var batch = Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        for (int i = 0; i < 4; i++)
        {
            var a = Compositor.CreateScalarKeyFrameAnimation();
            a.InsertKeyFrame(1f, (float)angles[i], ease);
            a.Duration = TimeSpan.FromMilliseconds(ms);
            limbs[i].StartAnimation("RotationAngleInDegrees", a);
        }
        batch.Completed += (_, _) => done.TrySetResult();
        batch.End();
        return done.Task;
    }

    // ------------------------------------------------------------ swaying in your hand

    // The trick every drag-and-tilt UI uses (Framer Motion's useVelocity, react-spring's card stacks): the tilt follows
    // how fast you're moving, capped so it can never go wild, and a spring smooths the tilt so it leans in as you speed
    // up and settles upright as you stop. He pivots at the grab point, so he trails behind the hand like a thing on a hook.
    private static readonly Point Hands = new(13, 1.5);   // where his raised hands meet, above his head: the grip
    private const int GripMs = 160;                        // the grip slides from where you touched him to his hands over this long
    private Point _grabFrom;
    private DateTime _grabAt;
    private const float TiltPerSpeed = 0.056f;   // degrees per px/s: 500 px/s across the window leans him about 28°
    private const float MaxTilt = 35f;           // he leans, he never goes flat
    private const float Stiffness = 160f;        // spring pulling the tilt toward its target
    private const float SpringDamping = 20f;     // near critical: settles in a few hundred ms with a hint of overshoot
    private Vector2 _hand, _pivot, _pivotVel;
    private float _tilt, _tiltVel;
    private DateTime _lastSwing;
    private bool _swinging;

    private void StartSwing(Point pointer)
    {
        _tilt = Body.RotationAngleInDegrees;
        _tiltVel = 0;
        _hand = _pivot = new Vector2((float)pointer.X, (float)pointer.Y);
        _pivotVel = Vector2.Zero;
        _lastSwing = DateTime.UtcNow;
        Body.CenterPoint = new Vector3((float)_grabOffset.X, (float)_grabOffset.Y, 0);
        if (!_swinging) { Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += SwingFrame; _swinging = true; }
    }

    private void StopSwing()
    {
        if (!_swinging) return;
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= SwingFrame;
        _swinging = false;
    }

    private void SwingFrame(object? sender, object e)
    {
        var now = DateTime.UtcNow;
        float dt = (float)Math.Clamp((now - _lastSwing).TotalSeconds, 0.001, 0.05);
        _lastSwing = now;

        // hand speed, smoothed: pointer events come in bursts and a raw frame-to-frame speed flickers
        var vel = (_hand - _pivot) / dt;
        _pivotVel = Vector2.Lerp(_pivotVel, vel, 0.3f);
        _pivot = _hand;

        // the grip slides to his hands, then stays; position follows the hand from the same frame as the tilt
        float grip = Math.Clamp((float)(now - _grabAt).TotalMilliseconds / GripMs, 0, 1);
        grip = 1 - (1 - grip) * (1 - grip);   // ease out
        _grabOffset = new Point(_grabFrom.X + (Hands.X - _grabFrom.X) * grip, _grabFrom.Y + (Hands.Y - _grabFrom.Y) * grip);
        Body.CenterPoint = new Vector3((float)_grabOffset.X, (float)_grabOffset.Y, 0);
        Body.Properties.InsertVector3("Translation", new Vector3(_hand.X - (float)_grabOffset.X, _hand.Y - (float)_grabOffset.Y, 0));

        // lean with the motion: moving right, his feet trail left (clockwise), and the other way round
        float target = Math.Clamp(_pivotVel.X * TiltPerSpeed, -MaxTilt, MaxTilt);
        float acc = Stiffness * (target - _tilt) - SpringDamping * _tiltVel;
        _tiltVel += acc * dt;
        _tilt += _tiltVel * dt;
        Body.RotationAngleInDegrees = _tilt;
    }

    // ------------------------------------------------------------ body (compositor animations)

    // Made once and reused: every dance beat asks for them, and each new one is a native object freed only lazily.
    private CompositionEasingFunction? _enter, _exit, _accelerate, _smooth, _linear;
    private CompositionEasingFunction Enter => _enter ??= Compositor.CreateCubicBezierEasingFunction(new Vector2(0, 0), new Vector2(0, 1));
    private CompositionEasingFunction Exit => _exit ??= Compositor.CreateCubicBezierEasingFunction(new Vector2(1, 0), new Vector2(1, 1));
    private CompositionEasingFunction Accelerate => _accelerate ??= Compositor.CreateCubicBezierEasingFunction(new Vector2(0.5f, 0), new Vector2(1, 1));
    private CompositionEasingFunction Smooth => _smooth ??= Compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0), new Vector2(0.4f, 1));
    private CompositionEasingFunction Linear => _linear ??= Compositor.CreateLinearEasingFunction();

    private ScalarKeyFrameAnimation Scalar(CompositionEasingFunction ease, params (float At, float Value)[] frames)
    {
        var a = Compositor.CreateScalarKeyFrameAnimation();
        foreach (var (at, value) in frames) a.InsertKeyFrame(at, value, ease);
        return a;
    }

    private Vector3KeyFrameAnimation Vec(CompositionEasingFunction ease, params (float At, Vector3 Value)[] frames)
    {
        var a = Compositor.CreateVector3KeyFrameAnimation();
        foreach (var (at, value) in frames) a.InsertKeyFrame(at, value, ease);
        return a;
    }

    /// <summary>Run several compositor animations for the same duration and wait for all of them.</summary>
    private Task Play(int ms, params (Visual Visual, string Property, KeyFrameAnimation Animation)[] items)
    {
        var done = new TaskCompletionSource();
        var batch = Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        foreach (var (visual, property, animation) in items)
        {
            animation.Duration = TimeSpan.FromMilliseconds(ms);
            visual.StartAnimation(property, animation);
        }
        batch.Completed += (_, _) => done.TrySetResult();
        batch.End();
        return done.Task;
    }
}

internal static class AnimationExtensions
{
    public static KeyFrameAnimation With(this KeyFrameAnimation a, int ms)
    {
        a.Duration = TimeSpan.FromMilliseconds(ms);
        return a;
    }

    /// <summary>Run a UI-thread action from a background task and await its task.</summary>
    public static Task EnqueueAsync(this Microsoft.UI.Dispatching.DispatcherQueue queue, Func<Task> action)
    {
        var tcs = new TaskCompletionSource();
        queue.TryEnqueue(async () => { try { await action(); tcs.TrySetResult(); } catch (Exception e) { tcs.TrySetException(e); } });
        return tcs.Task;
    }
}
