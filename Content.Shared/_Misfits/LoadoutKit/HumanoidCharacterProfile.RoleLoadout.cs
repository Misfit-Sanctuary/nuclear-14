// #Cythisiax Added - Loadouts per role. Every loadout pick carries the role it was made for, so one
// character can have a different loadout for each job they play. A role nobody has set up yet uses the
// character's old shared picks, so nothing is lost from before this. Once a role is saved from the
// Loadout sheet it gets a hidden marker pick, which says this role has its own set now, even an empty
// one. Patreon picks aren't per role, they stay shared and go with every role.
// Handing the rest of the game a copy of the profile with only one role's picks in it means the point
// budget and the "only one of these" limits all count that role alone, without touching their code.

using System.Linq;
using Content.Shared._Misfits.Supporter;
using Content.Shared.Clothing.Loadouts.Prototypes;
using Content.Shared.Clothing.Loadouts.Systems;
using Robust.Shared.Prototypes;

namespace Content.Shared.Preferences;

public sealed partial class HumanoidCharacterProfile
{
    public const string RoleLoadoutMarker = "MisfitsRoleLoadoutMarker";

    public bool HasRoleLoadout(string job)
    {
        return _loadoutPreferences.Any(l => l.Job == job);
    }

    // The picks that go with this role, its own set when it has one, the old shared picks when it
    // doesn't, plus Patreon picks either way
    public List<LoadoutPreference> RoleLoadouts(string job, IPrototypeManager prototypes)
    {
        var own = HasRoleLoadout(job);
        var result = new List<LoadoutPreference>();
        foreach (var pick in _loadoutPreferences)
        {
            if (pick.LoadoutName == RoleLoadoutMarker)
                continue;

            if (own ? pick.Job == job : pick.Job == null)
            {
                result.Add(pick);
                continue;
            }

            if (own && pick.Job == null && IsSupporterLoadout(pick, prototypes))
                result.Add(pick);
        }

        return result;
    }

    public HumanoidCharacterProfile ForRoleLoadout(string job, IPrototypeManager prototypes)
    {
        return new HumanoidCharacterProfile(this) { _loadoutPreferences = RoleLoadouts(job, prototypes).ToHashSet() };
    }

    // Swaps out one role's whole set. Patreon picks aren't part of a role so they're left alone.
    public HumanoidCharacterProfile WithRoleLoadout(string job, IEnumerable<LoadoutPreference> picks, IPrototypeManager prototypes)
    {
        var list = new HashSet<LoadoutPreference>(_loadoutPreferences);
        list.RemoveWhere(l => l.Job == job);
        list.Add(new LoadoutPreference(RoleLoadoutMarker, job: job) { Selected = true });

        foreach (var pick in picks)
        {
            if (pick.LoadoutName == RoleLoadoutMarker || IsSupporterLoadout(pick, prototypes))
                continue;

            list.Add(new LoadoutPreference(
                pick.LoadoutName,
                pick.CustomName,
                pick.CustomDescription,
                pick.CustomColorTint,
                pick.CustomHeirloom,
                job) { Selected = true });
        }

        return new HumanoidCharacterProfile(this) { _loadoutPreferences = list };
    }

    private static bool IsSupporterLoadout(Loadout pick, IPrototypeManager prototypes)
    {
        return prototypes.TryIndex<LoadoutPrototype>(pick.LoadoutName, out var proto)
            && proto.SupporterTier != SupporterTier.None;
    }
}
