// #Cythisiax Added - Job tiers. A tier just bundles a faction's jobs under one row in the lobby and
// latejoin lists, like NCRA Enlisted, NCO and Officer. It only changes how the list looks. Every job
// inside keeps its own slots, playtime, bans, gear and rank pins exactly like before. A job joins a
// tier by naming it in its job yaml.

using Robust.Shared.Prototypes;

namespace Content.Shared._Misfits.JobTier;

[Prototype("jobTier")]
public sealed partial class JobTierPrototype : IPrototype
{
    [IdDataField]
    public string ID { get; private set; } = default!;

    [DataField(required: true)]
    public LocId Name;

    public string LocalizedName => Loc.GetString(Name);
}
