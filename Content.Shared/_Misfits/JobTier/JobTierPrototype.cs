// #Cythisiax Added - Job tiers. A tier just bundles a faction's jobs under one row in the lobby and
// latejoin lists, like NCRA Enlisted, NCO and Officer. It only changes how the list looks. Every job
// inside keeps its own slots, playtime, bans, gear and rank pins exactly like before. A job joins a
// tier by naming it in its job yaml.
// A tier can also name the department its row sits in. Then jobs from other departments that join it,
// like the Knight-Lancer from the Lancers, show in that row instead of under their own department.
// Their department stays the same for hours and loadouts, only the list moves them.
// A tier can also turn the rank pick off. Then it's just a folder that tidies a few jobs away, like the
// Enclave scientists or the NCR civilians, and each job keeps its own rank dropdown like before.
// The row shows its top job's icon next to its name, a tier can name its own icon instead.

using System.Linq;
using Content.Shared.Roles;
using Content.Shared.StatusIcon;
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

    [DataField]
    public ProtoId<DepartmentPrototype>? Department;

    [DataField]
    public bool RankPick = true;

    [DataField]
    public ProtoId<JobIconPrototype>? Icon;

    // The jobs a department shows in the job lists. Jobs whose tier row lives in another department go
    // there, and jobs from elsewhere whose tier row lives here come in.
    public static IEnumerable<ProtoId<JobPrototype>> ListedRoles(DepartmentPrototype department, IPrototypeManager prototypes)
    {
        foreach (var role in department.Roles)
        {
            var home = HomeDepartment(role, prototypes);
            if (home == null || home == department.ID)
                yield return role;
        }

        foreach (var other in prototypes.EnumeratePrototypes<DepartmentPrototype>())
        {
            if (other.ID == department.ID)
                continue;

            foreach (var role in other.Roles)
            {
                if (HomeDepartment(role, prototypes) == department.ID && !department.Roles.Contains(role))
                    yield return role;
            }
        }
    }

    private static string? HomeDepartment(ProtoId<JobPrototype> role, IPrototypeManager prototypes)
    {
        if (!prototypes.TryIndex(role, out var job) || job.Tier is not { } tierId
            || !prototypes.TryIndex(tierId, out var tier) || tier.Department is not { } home)
            return null;

        return home;
    }
}
