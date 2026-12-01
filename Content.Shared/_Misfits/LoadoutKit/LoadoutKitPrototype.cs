// #Cythisiax Added - Faction loadout list. Each faction gets one of these with the slots a player fills
// on the lobby Loadout sheet (a primary, a secondary, one of each clothing piece and a few misc items) and
// the items allowed in them. Whatever they pick is what they spawn wearing and carrying as that role. It
// works like the NCR req vendors. Each job has an authority level, an item is only offered when the job's
// level is at least the item's tier, and sections or single items can be kept to certain jobs.
// A faction can also give its rank pins their own levels, then the pin the player wears decides what
// they can pick instead of the job, so a Private and a Specialist in the same job get different gear.
// An item can also ask for hours played in a role, like the Legion power armor needing 20 hours as a
// Prime Decanus. Without the hours it shows locked, and the server won't save it or hand it out.
// A kit can name a parent and take its slot list from it, so every faction kit just says parent Default
// and the slots live in one place. Slots say which one is the primary and secondary weapon, so the slot
// names themselves can be anything.

using Content.Shared.Players.PlayTimeTracking;
using Content.Shared.Roles;
using Content.Shared.Traits;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.TypeSerializers.Implementations.Custom.Prototype.Array;

namespace Content.Shared._Misfits.LoadoutKit;

[Prototype("loadoutKit")]
public sealed partial class LoadoutKitPrototype : IPrototype, IInheritingPrototype
{
    [IdDataField]
    public string ID { get; private set; } = default!;

    [ParentDataField(typeof(AbstractPrototypeIdArraySerializer<LoadoutKitPrototype>))]
    public string[]? Parents { get; private set; }

    [AbstractDataField]
    [NeverPushInheritance]
    public bool Abstract { get; private set; }

    // the jobs that get this kit and their authority level, same numbers as the req vendors
    [DataField]
    public Dictionary<ProtoId<JobPrototype>, int> JobTiers = new();

    // #Cythisiax Added - rank pins with their own level, the worn pin wins over the job's level
    [DataField]
    public Dictionary<EntProtoId, int> PinTiers = new();

    // taken from the parent when the kit doesn't list its own
    [DataField]
    public List<LoadoutKitSlot> Slots = new();

    [DataField]
    public List<LoadoutKitSection> Sections = new();

    // the slot layout every role without a faction kit uses on the Loadout sheet, it hands out nothing itself
    // the layout for roles with no faction kit, never passed down to kits that use it as a parent
    [DataField]
    [NeverPushInheritance]
    public bool Default;

    public bool TryGetSlot(string id, out LoadoutKitSlot slot)
    {
        foreach (var candidate in Slots)
        {
            if (candidate.Id != id)
                continue;

            slot = candidate;
            return true;
        }

        slot = default!;
        return false;
    }

    // Every item this job can put in this slot, in list order, each item once
    public List<EntProtoId> ItemsFor(string job, string slot, string? pin = null,
        IReadOnlyDictionary<string, TimeSpan>? playtime = null)
    {
        var result = new List<EntProtoId>();
        foreach (var (id, _, allowed, _, _) in EntriesFor(job, slot, pin, playtime))
        {
            if (allowed)
                result.Add(id);
        }

        return result;
    }

    // the pin's level when the kit gives that pin one, the job's level otherwise
    public int LevelFor(string job, string? pin = null)
    {
        if (!JobTiers.TryGetValue(job, out var level))
            return 0;

        return pin != null && PinTiers.TryGetValue(pin, out var pinLevel) ? pinLevel : level;
    }

    // Every item in this slot the job could ever see, with the tier it needs and whether this job has
    // that tier, so the builder can show higher tier gear greyed out instead of hiding it. Hours is how
    // many hours are still missing for items that ask for playtime, 0 when there's nothing missing, and
    // Tracker is the role those hours go in. Without playtime handed in, items that ask for hours count as locked.
    public List<(EntProtoId Id, int Tier, bool Allowed, int Hours, string? Tracker)> EntriesFor(string job, string slot,
        string? pin = null, IReadOnlyDictionary<string, TimeSpan>? playtime = null)
    {
        var result = new List<(EntProtoId Id, int Tier, bool Allowed, int Hours, string? Tracker)>();
        if (!JobTiers.ContainsKey(job))
            return result;

        // #Cythisiax Added - a slot that shares another slot's list, like the extra bag
        if (TryGetSlot(slot, out var slotDef) && slotDef.ItemsFrom is { } source)
            slot = source;

        var level = LevelFor(job, pin);

        foreach (var section in Sections)
        {
            if (section.Jobs is { Count: > 0 } sectionJobs && !sectionJobs.Contains(job))
                continue;

            foreach (var entry in section.Entries)
            {
                if (entry.Slot != slot || result.Exists(r => r.Id == entry.Id))
                    continue;

                if (entry.Jobs is { Count: > 0 } entryJobs && !entryJobs.Contains(job))
                    continue;

                var missing = MissingHours(entry, playtime);
                result.Add((entry.Id, entry.Tier, entry.Tier <= level && missing == 0, missing, entry.Tracker?.Id));
            }
        }

        return result;
    }

    // hours still needed for an item that asks for playtime, 0 when it doesn't or they have them
    private static int MissingHours(LoadoutKitEntry entry, IReadOnlyDictionary<string, TimeSpan>? playtime)
    {
        if (entry.Hours <= 0 || entry.Tracker is not { } tracker)
            return 0;

        var played = playtime?.GetValueOrDefault(tracker) ?? TimeSpan.Zero;
        var needed = TimeSpan.FromHours(entry.Hours) - played;
        return needed <= TimeSpan.Zero ? 0 : (int) Math.Ceiling(needed.TotalHours);
    }

    // Checks a whole kit, right slots, allowed items and no slot over its count
    public bool IsValid(string job, IReadOnlyList<LoadoutKitPick> picks, string? pin = null,
        IReadOnlyDictionary<string, TimeSpan>? playtime = null)
    {
        if (!JobTiers.ContainsKey(job))
            return false;

        var counts = new Dictionary<string, int>();
        foreach (var pick in picks)
        {
            if (!TryGetSlot(pick.Slot, out var slot))
                return false;

            counts[pick.Slot] = counts.GetValueOrDefault(pick.Slot) + 1;
            if (counts[pick.Slot] > slot.Count)
                return false;

            if (!Allows(job, pick.Slot, pick.Item, pin, playtime))
                return false;
        }

        return true;
    }

    // whether this pick can go in this slot, an empty pick is fine on any worn spot
    public bool Allows(string job, string slot, string item, string? pin = null,
        IReadOnlyDictionary<string, TimeSpan>? playtime = null)
    {
        if (item == LoadoutKitPick.Empty)
            return TryGetSlot(slot, out var worn) && worn.EquipSlot != null;

        return ItemsFor(job, slot, pin, playtime).Contains(item);
    }

    // the id of the slot that holds this kind of weapon, null when the kit has none
    public string? WeaponSlot(LoadoutKitWeapon weapon)
    {
        foreach (var slot in Slots)
        {
            if (slot.Weapon == weapon)
                return slot.Id;
        }

        return null;
    }

    public static LoadoutKitPrototype? ForJob(IPrototypeManager prototypes, string job)
    {
        foreach (var kit in prototypes.EnumeratePrototypes<LoadoutKitPrototype>())
        {
            if (kit.JobTiers.ContainsKey(job))
                return kit;
        }

        return null;
    }

    // The sheet layout for a role, its faction kit when it has one, the default layout when it doesn't
    public static LoadoutKitPrototype? LayoutFor(IPrototypeManager prototypes, string job)
    {
        if (ForJob(prototypes, job) is { } kit)
            return kit;

        foreach (var layout in prototypes.EnumeratePrototypes<LoadoutKitPrototype>())
        {
            if (layout.Default)
                return layout;
        }

        return null;
    }
}

[DataDefinition]
public sealed partial class LoadoutKitSlot
{
    [DataField(required: true)]
    public string Id = string.Empty;

    [DataField(required: true)]
    public LocId Name;

    // how many items go in this slot, misc takes a handful, the rest take one
    [DataField]
    public int Count = 1;

    // where the item is worn on the preview in the kit builder, empty for weapons and misc
    [DataField]
    public string? EquipSlot;

    // where the slot sits around the character in the kit builder, and the inventory slot picture it uses
    [DataField]
    public LoadoutKitColumn Column = LoadoutKitColumn.Misc;

    [DataField]
    public string Icon = "pocket";

    // #Cythisiax Added - which weapon this slot holds, the primary goes on the back or suit storage at spawn
    [DataField]
    public LoadoutKitWeapon Weapon = LoadoutKitWeapon.None;

    // #Cythisiax Added - the perk a character needs before this slot can be used, like Pack Mule for the extra bag
    [DataField]
    public ProtoId<TraitPrototype>? Trait;

    // #Cythisiax Added - the slot whose gear list this one shares, the extra bag offers the same bags as the backpack
    [DataField]
    public string? ItemsFrom;
}

public enum LoadoutKitWeapon : byte
{
    None,
    Primary,
    Secondary,
}

public enum LoadoutKitColumn : byte
{
    Left,
    Right,
    Weapons,
    Misc,
}

[DataDefinition]
public sealed partial class LoadoutKitSection
{
    [DataField]
    public string? Name;

    [DataField]
    public List<ProtoId<JobPrototype>>? Jobs;

    [DataField(required: true)]
    public List<LoadoutKitEntry> Entries = new();
}

[DataDefinition]
public sealed partial class LoadoutKitEntry
{
    [DataField(required: true)]
    public EntProtoId Id;

    [DataField(required: true)]
    public string Slot = string.Empty;

    [DataField]
    public int Tier = 1;

    [DataField]
    public List<ProtoId<JobPrototype>>? Jobs;

    // #Cythisiax Added - hours needed in this playtime tracker before the item unlocks
    [DataField]
    public ProtoId<PlayTimeTrackerPrototype>? Tracker;

    [DataField]
    public int Hours;
}
