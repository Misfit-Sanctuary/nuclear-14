// #Cythisiax Added - Custom loadout kit list. Each faction gets one of these with the slots a player
// fills in the lobby kit builder (a primary, a secondary, one of each clothing piece and a few misc
// items) and the items allowed in them. It works like the NCR req vendors. Each job has an authority
// level, an item is only offered when the job's level is at least the item's tier, and sections or
// single items can be kept to certain jobs. These are free extras, nothing comes out of vendor stock.

using Content.Shared.Roles;
using Robust.Shared.Prototypes;

namespace Content.Shared._Misfits.LoadoutKit;

[Prototype("loadoutKit")]
public sealed partial class LoadoutKitPrototype : IPrototype
{
    [IdDataField]
    public string ID { get; private set; } = default!;

    // the jobs that get this kit and their authority level, same numbers as the req vendors
    [DataField]
    public Dictionary<ProtoId<JobPrototype>, int> JobTiers = new();

    [DataField(required: true)]
    public List<LoadoutKitSlot> Slots = new();

    [DataField]
    public List<LoadoutKitSection> Sections = new();

    // the slot layout every role without a faction kit uses on the Loadout sheet, it hands out nothing itself
    [DataField]
    public bool Default;

    // when on, picked clothing replaces what the role spawns wearing in that spot instead of coming as a
    // spare in the pocket kit, weapons and misc still come in the kit
    [DataField]
    public bool SwapStartingGear;

    // the item handed out at spawn that unpacks the kit
    [DataField]
    public EntProtoId KitItem = "MisfitsCustomLoadoutKit";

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
    public List<EntProtoId> ItemsFor(string job, string slot)
    {
        var result = new List<EntProtoId>();
        foreach (var (id, _, allowed) in EntriesFor(job, slot))
        {
            if (allowed)
                result.Add(id);
        }

        return result;
    }

    public int LevelFor(string job)
    {
        return JobTiers.TryGetValue(job, out var level) ? level : 0;
    }

    // Every item in this slot the job could ever see, with the tier it needs and whether this job has
    // that tier, so the builder can show higher tier gear greyed out instead of hiding it
    public List<(EntProtoId Id, int Tier, bool Allowed)> EntriesFor(string job, string slot)
    {
        var result = new List<(EntProtoId Id, int Tier, bool Allowed)>();
        if (!JobTiers.TryGetValue(job, out var level))
            return result;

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

                result.Add((entry.Id, entry.Tier, entry.Tier <= level));
            }
        }

        return result;
    }

    // Checks a whole kit, right slots, allowed items and no slot over its count
    public bool IsValid(string job, IReadOnlyList<LoadoutKitPick> picks)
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

            if (!Allows(job, pick.Slot, pick.Item))
                return false;
        }

        return true;
    }

    // whether this pick can go in this slot, an empty pick is fine on any worn spot when gear gets swapped
    public bool Allows(string job, string slot, string item)
    {
        if (item == LoadoutKitPick.Empty)
            return SwapStartingGear && TryGetSlot(slot, out var worn) && worn.EquipSlot != null;

        return ItemsFor(job, slot).Contains(item);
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
}
