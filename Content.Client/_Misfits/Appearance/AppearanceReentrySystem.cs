// #Cythisiax Added - redraws things when they come back into view so people
// don't stay stuck lying down or showing an old look after you walk back to them
using Robust.Client.GameObjects;

namespace Content.Client._Misfits.Appearance;

public sealed class AppearanceReentrySystem : EntitySystem
{
    [Dependency] private readonly AppearanceSystem _appearance = default!;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<AppearanceComponent, EntParentChangedMessage>(OnParentChanged);
    }

    private void OnParentChanged(Entity<AppearanceComponent> ent, ref EntParentChangedMessage args)
    {
        if (args.OldParent is { } old && old.IsValid())
            return;

        _appearance.QueueUpdate(ent, ent.Comp);
    }
}
