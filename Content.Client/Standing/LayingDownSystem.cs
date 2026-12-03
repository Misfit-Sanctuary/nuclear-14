using Content.Shared.Buckle;
using Content.Shared.Rotation;
using Content.Shared.Standing;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Shared.Configuration;
using Robust.Shared.Timing;

namespace Content.Client.Standing;

public sealed class LayingDownSystem : SharedLayingDownSystem
{
    [Dependency] private readonly IGameTiming _timing = default!;
    [Dependency] private readonly IEyeManager _eyeManager = default!;
    [Dependency] private readonly StandingStateSystem _standing = default!;
    [Dependency] private readonly AnimationPlayerSystem _animation = default!;
    [Dependency] private readonly SharedBuckleSystem _buckle = default!;
    [Dependency] private readonly AppearanceSystem _appearance = default!; // #Cythisiax Added - for the stuck lying fix
    [Dependency] private readonly Content.Client.Rotation.RotationVisualizerSystem _rotationVisuals = default!; // #Cythisiax Added - for the stuck lying fix

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<LayingDownComponent, MoveEvent>(OnMovementInput);
        SubscribeNetworkEvent<CheckAutoGetUpEvent>(OnCheckAutoGetUp);
    }

    public override void Update(float frameTime)
    {
        // Update draw depth of laying down entities as necessary
        var query = EntityQueryEnumerator<LayingDownComponent, StandingStateComponent, SpriteComponent>();
        while (query.MoveNext(out var uid, out var layingDown, out var standing, out var sprite))
        {
            // Do not modify the entities draw depth if it's modified externally
            if (sprite.DrawDepth != layingDown.NormalDrawDepth && sprite.DrawDepth != layingDown.CrawlingUnderDrawDepth)
                continue;

            sprite.DrawDepth = standing.CurrentState is StandingState.Lying && layingDown.IsCrawlingUnder
                ? layingDown.CrawlingUnderDrawDepth
                : layingDown.NormalDrawDepth;
        }

        query.Dispose();
    }

    // #Cythisiax Added - people kept showing as lying down while walking around after you
    // went away and came back, until you reconnected. The server's appearance data is the
    // one that's right, so if it says they're up but the sprite is still on its side, stand it back up.
    public override void FrameUpdate(float frameTime)
    {
        base.FrameUpdate(frameTime);

        var query = EntityQueryEnumerator<LayingDownComponent, RotationVisualsComponent, SpriteComponent, AppearanceComponent>();
        while (query.MoveNext(out var uid, out _, out var rotation, out var sprite, out var appearance))
        {
            if (!IsStuckLying(uid, rotation, sprite, appearance))
                continue;

            Log.Warning($"{ToPrettyString(uid)} was drawn lying down while it's standing, fixing it. client standing state {CompOrNull<StandingStateComponent>(uid)?.CurrentState}");
            _rotationVisuals.AnimateSpriteRotation(uid, sprite, rotation.VerticalRotation, rotation.AnimationTime);
        }
    }

    // #Cythisiax Added - true when the server says upright but the sprite is still turned on its side
    private bool IsStuckLying(EntityUid uid, RotationVisualsComponent rotation, SpriteComponent sprite, AppearanceComponent appearance)
    {
        // no data means upright, same as how the rotation visuals read it
        if (_appearance.TryGetData<RotationState>(uid, RotationVisuals.RotationState, out var state, appearance)
            && state != RotationState.Vertical)
            return false;

        // only a full sideways turn counts, small tilts like waddling are fine
        var off = Angle.ShortestDistance(sprite.Rotation, rotation.VerticalRotation);
        if (Math.Abs(off.Degrees) < 45)
            return false;

        if ((MetaData(uid).Flags & MetaDataFlags.Detached) != 0
            || _buckle.IsBuckled(uid)
            || _animation.HasRunningAnimation(uid, "rotate"))
            return false;

        return true;
    }

    private void OnMovementInput(EntityUid uid, LayingDownComponent component, MoveEvent args)
    {
        // #Cythisiax Fixed - also check the server's appearance says lying, a stale standing state
        // on our side used to flip walking people onto their side every step
        if (!_timing.IsFirstTimePredicted
            || !_standing.IsDown(uid)
            || !_appearance.TryGetData<RotationState>(uid, RotationVisuals.RotationState, out var rotationState)
            || rotationState != RotationState.Horizontal
            || _buckle.IsBuckled(uid)
            || _animation.HasRunningAnimation(uid, "rotate")
            || !TryComp<TransformComponent>(uid, out var transform)
            || !TryComp<SpriteComponent>(uid, out var sprite)
            || !TryComp<RotationVisualsComponent>(uid, out var rotationVisuals))
            return;

        var rotation = transform.LocalRotation + (_eyeManager.CurrentEye.Rotation - (transform.LocalRotation - transform.WorldRotation));

        if (rotation.GetDir() is Direction.SouthEast or Direction.East or Direction.NorthEast or Direction.North)
        {
            rotationVisuals.HorizontalRotation = Angle.FromDegrees(270);
            sprite.Rotation = Angle.FromDegrees(270);
            return;
        }

        rotationVisuals.HorizontalRotation = Angle.FromDegrees(90);
        sprite.Rotation = Angle.FromDegrees(90);
    }

    private void OnCheckAutoGetUp(CheckAutoGetUpEvent ev, EntitySessionEventArgs args)
    {
        if (!_timing.IsFirstTimePredicted)
            return;

        var uid = GetEntity(ev.User);

        if (!TryComp<TransformComponent>(uid, out var transform) || !TryComp<RotationVisualsComponent>(uid, out var rotationVisuals))
            return;

        var rotation = transform.LocalRotation + (_eyeManager.CurrentEye.Rotation - (transform.LocalRotation - transform.WorldRotation));

        if (rotation.GetDir() is Direction.SouthEast or Direction.East or Direction.NorthEast or Direction.North)
        {
            rotationVisuals.HorizontalRotation = Angle.FromDegrees(270);
            return;
        }

        rotationVisuals.HorizontalRotation = Angle.FromDegrees(90);
    }
}
