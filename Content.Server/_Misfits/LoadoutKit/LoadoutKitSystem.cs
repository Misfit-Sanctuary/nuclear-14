// #Cythisiax Added - Faction loadouts. Players pick the gear for every slot per character per role on the
// Loadout sheet in the lobby, from that faction's list (with the same job and tier gates as the req
// vendors). It's saved here, and every pick gets checked against the list again before it's kept.
// When they spawn as that role they come in wearing it, there's nothing to unpack.
//  - Clothing goes on in place of what the role normally wears there. Whatever was inside the old piece
//    moves into the new one or their bag, and anything that fell off with it, like the ID and belt with a
//    uniform, goes back on. Picking Nothing leaves that spot empty. A rank pin on the neck is never lost,
//    it gets pinned to their armor or uniform when a neck pick takes its spot.
//  - The primary goes on their suit storage or back, the secondary on their belt, misc in their pockets,
//    and whatever doesn't fit goes in the bag.
//  - Picking a primary or secondary takes away the rank weapon kit. They get the ammo from whichever of the
//    faction's rank kit sets each weapon comes in, their own rank's sets first, in their bag. The first
//    weapon also brings that set's gauze, stimpak and food, never its armor, clothing or grenades.
//    Pocket kits that only hold clothing, like the Centurion's armor pick, stay where they are.
// Factions that hand out gear by rank pin check it against the pin they wear in that role. At spawn a role
// with rank pins waits until its pin is on, so a rank that was full and got dropped a step gets that
// step's gear. Weapons no rank kit carries come with two spare magazines or cells of their own.
// Items that came off the list since they saved, or that their rank can't have anymore, just get left out.

using System.Linq;
using System.Threading.Tasks;
using Content.Server._Misfits.Clothing.Pins;
using Content.Server._Misfits.FactionRank;
using Content.Server.Database;
using Content.Server.Explosion.Components;
using Content.Server.GameTicking;
using Content.Server.Power.Components;
using Content.Server.Storage.Components;
using Content.Server.UndecidedLoadout.Components;
using Content.Shared._Misfits.Clothing.Pins;
using Content.Shared._Misfits.FactionRank;
using Content.Shared._Misfits.LoadoutKit;
using Content.Shared.Clothing.Components;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Explosion.Components;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Inventory;
using Content.Shared.Roles;
using Content.Shared.Storage;
using Content.Shared.Storage.EntitySystems;
using Content.Shared.UndecidedLoadout;
using Content.Shared.Weapons.Melee;
using Content.Shared.Weapons.Ranged.Components;
using Robust.Shared.Containers;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;

namespace Content.Server._Misfits.LoadoutKit;

public sealed class LoadoutKitSystem : EntitySystem
{
    [Dependency] private readonly IServerDbManager _db = default!;
    [Dependency] private readonly IPrototypeManager _proto = default!;
    [Dependency] private readonly InventorySystem _inventory = default!;
    [Dependency] private readonly SharedHandsSystem _hands = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;
    [Dependency] private readonly SharedContainerSystem _container = default!;
    [Dependency] private readonly SharedStorageSystem _storage = default!;
    [Dependency] private readonly IComponentFactory _factory = default!;
    [Dependency] private readonly FactionRankSystem _rank = default!;
    [Dependency] private readonly ClothingPinSystem _pins = default!;
    [Dependency] private readonly Content.Server.Players.PlayTimeTracking.PlayTimeTrackingManager _playTime = default!; // #Cythisiax Added - gear that needs hours in a role

    // more than every slot filled is never a real loadout
    private const int MaxPicks = 40;

    private static readonly string[] PocketSlots = { "pocket1", "pocket2" };
    private static readonly string[] PrimarySlots = { "suitstorage", "back" };

    public override void Initialize()
    {
        SubscribeNetworkEvent<RequestLoadoutKitEvent>(OnRequest);
        SubscribeNetworkEvent<SaveLoadoutKitEvent>(OnSave);
        SubscribeLocalEvent<PlayerSpawnCompleteEvent>(OnPlayerSpawnComplete);
        SubscribeLocalEvent<FactionPinAppliedEvent>(OnPinApplied); // #Cythisiax Added
    }

    private async void OnRequest(RequestLoadoutKitEvent ev, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (LoadoutKitPrototype.ForJob(_proto, ev.Job) is not { } kit)
            return;

        var pin = await _rank.GetWornPinAsync(session, ev.CharacterName, ev.Job);
        var picks = await LoadPicks(session, ev.CharacterName, ev.Job, kit, pin);
        RaiseNetworkEvent(new LoadoutKitStateEvent(ev.CharacterName, ev.Job, picks, false, pin), session);
    }

    private async void OnSave(SaveLoadoutKitEvent ev, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (string.IsNullOrWhiteSpace(ev.CharacterName)
            || LoadoutKitPrototype.ForJob(_proto, ev.Job) is not { } kit)
            return;

        var pin = await _rank.GetWornPinAsync(session, ev.CharacterName, ev.Job);
        if (ev.Picks.Count > MaxPicks || !kit.IsValid(ev.Job, ev.Picks, pin, Playtime(session))) // #Cythisiax Edited - hours too
        {
            // send back what's really saved so the sheet doesn't show picks that were turned down
            var current = await LoadPicks(session, ev.CharacterName, ev.Job, kit, pin);
            RaiseNetworkEvent(new LoadoutKitStateEvent(ev.CharacterName, ev.Job, current, false, pin), session);
            return;
        }

        try
        {
            await _db.UpsertFactionCharacterKitAsync(new FactionCharacterKit
            {
                PlayerId = session.UserId.UserId,
                CharacterName = ev.CharacterName,
                Job = ev.Job,
                Items = Write(ev.Picks),
            });
        }
        catch (Exception e)
        {
            Log.Error($"Failed to save loadout kit for {session.Name} ({ev.CharacterName}, {ev.Job}): {e}");
            return;
        }

        RaiseNetworkEvent(new LoadoutKitStateEvent(ev.CharacterName, ev.Job, ev.Picks.ToList(), true, pin), session);
    }

    #region Spawn

    private void OnPlayerSpawnComplete(PlayerSpawnCompleteEvent args)
    {
        // roles with rank pins wait for the pin to go on first
        if (args.JobId == null
            || !_proto.TryIndex<JobPrototype>(args.JobId, out var job)
            || job.Rank is { Pins.Count: > 0 })
            return;

        SpawnPicks(args.Mob, args.Player, args.Profile.Name, args.JobId, null);
    }

    private void OnPinApplied(FactionPinAppliedEvent args)
    {
        SpawnPicks(args.Mob, args.Player, args.CharacterName, args.Job, args.Pin);
    }

    private async void SpawnPicks(EntityUid mob, ICommonSession player, string characterName, string jobId, string? pin)
    {
        if (LoadoutKitPrototype.ForJob(_proto, jobId) is not { } kit)
            return;

        var picks = await LoadPicks(player, characterName, jobId, kit, pin);
        if (picks.Count == 0 || TerminatingOrDeleted(mob))
            return;

        // worn gear first, uniform before the rest so whatever hangs off it gets put back onto the new one
        var worn = picks
            .Where(p => kit.TryGetSlot(p.Slot, out var s) && s.EquipSlot != null)
            .OrderByDescending(p => kit.TryGetSlot(p.Slot, out var s) && s.EquipSlot == "jumpsuit")
            .ToList();

        foreach (var pick in worn)
        {
            if (kit.TryGetSlot(pick.Slot, out var slot) && slot.EquipSlot is { } equipSlot
                && WearerCanUse(mob, equipSlot)) // #Cythisiax Added - no extra bag without the Pack Mule perk
                SwapWorn(mob, equipSlot, pick.Item);
        }

        var weapons = new List<(string Item, bool Primary)>();
        var misc = new List<string>();
        foreach (var pick in picks)
        {
            if (!kit.TryGetSlot(pick.Slot, out var slot) || slot.EquipSlot != null || pick.Item == LoadoutKitPick.Empty)
                continue;

            if (slot.Column == LoadoutKitColumn.Weapons || slot.Weapon != LoadoutKitWeapon.None) // #Cythisiax Edited - the slot says which weapon it holds
                weapons.Add((pick.Item, slot.Weapon == LoadoutKitWeapon.Primary));
            else
                misc.Add(pick.Item);
        }

        if (weapons.Count > 0)
        {
            RemoveRankKit(mob);
            foreach (var (item, primary) in weapons)
                PlaceWeapon(mob, item, primary);

            foreach (var supply in WeaponSupplies(weapons.Select(w => w.Item).ToList(), jobId, kit))
                Stash(mob, Spawn(supply, _transform.GetMapCoordinates(mob)));
        }

        foreach (var item in misc)
        {
            if (_proto.HasIndex<EntityPrototype>(item))
                PlaceInPocket(mob, Spawn(item, _transform.GetMapCoordinates(mob)));
        }
    }

    #endregion

    #region Worn gear

    // Puts the picked item on in place of whatever's in that spot. When the new one can't be worn the old
    // one stays on and the new one goes in the bag. An empty pick just takes the old one off.
    private void SwapWorn(EntityUid mob, string equipSlot, string item)
    {
        if (item != LoadoutKitPick.Empty && !_proto.HasIndex<EntityPrototype>(item))
            return;

        if (!_inventory.TryGetSlots(mob, out var slots))
            return;

        // what comes off along with it, worn in spots that need this one
        var hanging = new List<(string Slot, EntityUid Item)>();
        foreach (var def in slots)
        {
            if (def.DependsOn == equipSlot && _inventory.TryGetSlotEntity(mob, def.Name, out var dependent))
                hanging.Add((def.Name, dependent.Value));
        }

        EntityUid? old = null;
        if (_inventory.TryGetSlotEntity(mob, equipSlot, out var current))
        {
            // Nothing on the neck never takes the rank pin off
            if (item == LoadoutKitPick.Empty && IsRankPin(current.Value))
                return;

            if (!_inventory.TryUnequip(mob, equipSlot, out old, silent: true, force: true))
                return;
        }

        EntityUid? replacement = null;
        if (item != LoadoutKitPick.Empty)
        {
            replacement = Spawn(item, _transform.GetMapCoordinates(mob));
            if (!_inventory.TryEquip(mob, replacement.Value, equipSlot, silent: true))
            {
                if (old != null)
                    _inventory.TryEquip(mob, old.Value, equipSlot, silent: true, force: true);
                PutBack(mob, hanging);
                Stash(mob, replacement.Value);
                return;
            }
        }

        PutBack(mob, hanging);

        if (old == null)
            return;

        // a rank pin that was on the neck goes onto their armor or uniform instead
        if (IsRankPin(old.Value))
        {
            _rank.WearPin(mob, old.Value);
            return;
        }

        MoveContents(mob, old.Value, replacement);
        Del(old.Value);
    }

    private bool IsRankPin(EntityUid item)
    {
        return HasComp<FactionRankComponent>(item) && HasComp<ClothingPinComponent>(item);
    }

    private void PutBack(EntityUid mob, List<(string Slot, EntityUid Item)> hanging)
    {
        foreach (var (slot, item) in hanging)
        {
            if (TerminatingOrDeleted(item) || _inventory.TryGetSlotEntity(mob, slot, out _))
                continue;

            if (!_inventory.TryEquip(mob, item, slot, silent: true, force: true))
                Stash(mob, item);
        }
    }

    // Whatever was inside the old piece goes into the new one, or the bag, or their hands. Pins move over
    // to the new piece, a rank pin that won't fit there goes wherever a rank pin can go.
    private void MoveContents(EntityUid mob, EntityUid from, EntityUid? to)
    {
        if (!TryComp<ContainerManagerComponent>(from, out var manager))
            return;

        foreach (var container in manager.Containers.Values.ToList())
        {
            foreach (var inside in container.ContainedEntities.ToList())
            {
                // power armor helmets and the like belong to the old piece and go with it
                if (HasComp<AttachedClothingComponent>(inside))
                    continue;

                if (!_container.Remove(inside, container, force: true))
                    continue;

                if (TryComp<ClothingPinComponent>(inside, out var pin))
                {
                    if (to != null && TryComp<ClothingComponent>(to, out var clothing)
                        && _pins.TryAttachPin(inside, pin, (to.Value, clothing), mob))
                        continue;

                    if (IsRankPin(inside))
                    {
                        _rank.WearPin(mob, inside);
                        continue;
                    }
                }

                if (to == null || !_storage.Insert(to.Value, inside, out _, playSound: false))
                    Stash(mob, inside);
            }
        }
    }

    #endregion

    #region Weapons and misc

    private void PlaceWeapon(EntityUid mob, string item, bool primary)
    {
        if (!_proto.HasIndex<EntityPrototype>(item))
            return;

        var weapon = Spawn(item, _transform.GetMapCoordinates(mob));
        if (primary)
        {
            foreach (var slot in PrimarySlots)
            {
                if (!_inventory.TryGetSlotEntity(mob, slot, out _)
                    && _inventory.TryEquip(mob, weapon, slot, silent: true))
                    return;
            }
        }
        else if (_inventory.TryGetSlotEntity(mob, "belt", out var belt)
                 && _storage.Insert(belt.Value, weapon, out _, playSound: false))
        {
            return;
        }

        PlaceInPocket(mob, weapon);
    }

    private void PlaceInPocket(EntityUid mob, EntityUid item)
    {
        foreach (var slot in PocketSlots)
        {
            if (!_inventory.TryGetSlotEntity(mob, slot, out _)
                && _inventory.TryEquip(mob, item, slot, silent: true))
                return;
        }

        Stash(mob, item);
    }

    // into the bag, then their hands, then the floor at their feet
    private void Stash(EntityUid mob, EntityUid item)
    {
        if (_inventory.TryGetSlotEntity(mob, "back", out var bag) && _storage.Insert(bag.Value, item, out _, playSound: false))
            return;

        if (!_hands.TryPickupAnyHand(mob, item))
            _transform.DropNextTo(item, mob);
    }

    // #Cythisiax Added - whether the wearer has what the slot asks of them, like Pack Mule for the extra bag
    private bool WearerCanUse(EntityUid mob, string equipSlot)
    {
        if (!_inventory.TryGetSlot(mob, equipSlot, out var definition))
            return false;

        if (definition.WearerComponents is not { } needed)
            return true;

        foreach (var (_, entry) in needed)
        {
            if (!HasComp(mob, entry.Component.GetType()))
                return false;
        }

        return true;
    }

    private void RemoveRankKit(EntityUid mob)
    {
        foreach (var slot in PocketSlots)
        {
            // #Cythisiax Edited - only kits that hand out weapons go, clothing only kits stay
            if (_inventory.TryGetSlotEntity(mob, slot, out var item)
                && TryComp<UndecidedLoadoutBackpackComponent>(item, out var rankKit)
                && KitHasWeapon(rankKit))
                Del(item.Value);
        }
    }

    // #Cythisiax Added - whether any set in a pocket kit hands out a gun or melee weapon
    private bool KitHasWeapon(UndecidedLoadoutBackpackComponent rankKit)
    {
        foreach (var setId in rankKit.PossibleSets)
        {
            if (!_proto.TryIndex<UndecidedLoadoutBackpackSetPrototype>(setId, out var set))
                continue;

            foreach (var content in set.Content)
            {
                if (!_proto.TryIndex<EntityPrototype>(content, out var crate)
                    || !crate.TryComp<SpawnItemsOnUseComponent>(out var spawns, _factory))
                    continue;

                foreach (var entry in spawns.Items)
                {
                    if (entry.PrototypeId is { } id && _proto.TryIndex<EntityPrototype>(id, out var proto) && IsWeapon(proto))
                        return true;
                }
            }
        }

        return false;
    }

    // The ammo and supplies that come with each picked weapon in its usual rank kit set. Looks in the
    // faction's rank kits first. A weapon none of them carry falls back to any set in the game, ammo only.
    private List<EntProtoId> WeaponSupplies(List<string> weapons, string job, LoadoutKitPrototype kit)
    {
        var sets = RankKitSets(job);
        foreach (var other in kit.JobTiers.Keys)
        {
            foreach (var set in RankKitSets(other))
            {
                if (!sets.Contains(set))
                    sets.Add(set);
            }
        }

        var allSets = _proto.EnumeratePrototypes<UndecidedLoadoutBackpackSetPrototype>().Select(s => s.ID).ToList();
        var result = new List<EntProtoId>();
        var first = true;
        foreach (var weapon in weapons)
        {
            var own = true;
            var kitItems = FindSetKit(weapon, sets);
            if (kitItems == null)
            {
                own = false;

                // #Cythisiax Added - no rank kit of the faction carries it, two spares of what it comes loaded with
                if (SpareMagazine(weapon) is { } spare)
                {
                    result.Add(spare);
                    result.Add(spare);
                    first = false;
                    continue;
                }

                kitItems = FindSetKit(weapon, allSets);
                if (kitItems == null)
                    continue;
            }

            foreach (var entry in kitItems)
            {
                if (entry.PrototypeId is not { } id || !_proto.TryIndex<EntityPrototype>(id, out var proto)
                    || IsWeapon(proto) || !IsAmmo(proto) && (!first || !own || !IsSupply(proto)))
                    continue;

                for (var i = 0; i < Math.Max(1, entry.Amount); i++)
                    result.Add(id);
            }

            first = false;
        }

        return result;
    }

    // the weapon sets the role's rank kit offers, read off its starting gear
    private List<string> RankKitSets(string job)
    {
        var result = new List<string>();
        if (!_proto.TryIndex<JobPrototype>(job, out var jobProto)
            || jobProto.StartingGear is not { } gearId
            || !_proto.TryIndex(gearId, out var gear))
            return result;

        foreach (var item in gear.Equipment.Values)
        {
            if (!_proto.TryIndex<EntityPrototype>(item, out var proto)
                || !proto.TryComp<UndecidedLoadoutBackpackComponent>(out var rankKit, _factory))
                continue;

            foreach (var set in rankKit.PossibleSets)
                result.Add(set.Id);
        }

        return result;
    }

    // #Cythisiax Added - the magazine or cell the weapon comes loaded with, when it takes one
    private EntProtoId? SpareMagazine(string weapon)
    {
        if (!_proto.TryIndex<EntityPrototype>(weapon, out var proto)
            || !proto.TryComp<ItemSlotsComponent>(out var slotsComp, _factory))
            return null;

        // read the slot list once, the prototype copy is only looked at, never changed
        var slots = slotsComp.Slots;
        if (!slots.TryGetValue("gun_magazine", out var magazine)
            || magazine.StartingItem is not { } item
            || !_proto.HasIndex<EntityPrototype>(item))
            return null;

        return item;
    }

    private List<EntitySpawnEntry>? FindSetKit(string weapon, List<string> sets)
    {
        foreach (var setId in sets)
        {
            if (!_proto.TryIndex<UndecidedLoadoutBackpackSetPrototype>(setId, out var set))
                continue;

            foreach (var content in set.Content)
            {
                if (_proto.TryIndex<EntityPrototype>(content, out var crate)
                    && crate.TryComp<SpawnItemsOnUseComponent>(out var spawns, _factory)
                    && spawns.Items.Any(e => e.PrototypeId == weapon))
                    return spawns.Items;
            }
        }

        return null;
    }

    private bool IsWeapon(EntityPrototype proto)
    {
        return proto.TryComp<GunComponent>(out _, _factory)
            || proto.TryComp<MeleeWeaponComponent>(out _, _factory);
    }

    // the everyday stuff in a set, anything that isn't worn and doesn't blow up
    private bool IsSupply(EntityPrototype proto)
    {
        return !proto.TryComp<ClothingComponent>(out _, _factory)
            && !proto.TryComp<OnUseTimerTriggerComponent>(out _, _factory)
            && !proto.TryComp<ExplosiveComponent>(out _, _factory);
    }

    private bool IsAmmo(EntityPrototype proto)
    {
        return proto.TryComp<BallisticAmmoProviderComponent>(out _, _factory)
            || proto.TryComp<CartridgeAmmoComponent>(out _, _factory)
            || proto.TryComp<BatteryComponent>(out _, _factory);
    }

    #endregion

    #region Saved picks

    // #Cythisiax Added - the player's role hours, empty when they aren't loaded so hour gear stays locked
    private IReadOnlyDictionary<string, TimeSpan> Playtime(ICommonSession session)
    {
        return _playTime.TryGetTrackerTimes(session, out var times) ? times : new Dictionary<string, TimeSpan>();
    }

    private async Task<List<LoadoutKitPick>> LoadPicks(ICommonSession session, string characterName, string job, LoadoutKitPrototype kit, string? pin)
    {
        FactionCharacterKit? row;
        try
        {
            row = await _db.GetFactionCharacterKitAsync(session.UserId.UserId, characterName, job);
        }
        catch (Exception e)
        {
            Log.Error($"Failed to load loadout kit for {session.Name} ({characterName}, {job}): {e}");
            return new List<LoadoutKitPick>();
        }

        if (row == null)
            return new List<LoadoutKitPick>();

        var playtime = Playtime(session); // #Cythisiax Added

        // keep only what's still on the list, and never more than a slot holds
        var result = new List<LoadoutKitPick>();
        var counts = new Dictionary<string, int>();
        foreach (var pick in Read(row.Items))
        {
            if (!kit.TryGetSlot(pick.Slot, out var slot)
                || counts.GetValueOrDefault(pick.Slot) >= slot.Count
                || !kit.Allows(job, pick.Slot, pick.Item, pin, playtime)) // #Cythisiax Edited - hours too
                continue;

            counts[pick.Slot] = counts.GetValueOrDefault(pick.Slot) + 1;
            result.Add(pick);
        }

        return result;
    }

    private static string Write(IEnumerable<LoadoutKitPick> picks)
    {
        return string.Join(';', picks.Select(p => $"{p.Slot}={p.Item}"));
    }

    private static IEnumerable<LoadoutKitPick> Read(string items)
    {
        foreach (var part in items.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var split = part.IndexOf('=');
            if (split <= 0 || split == part.Length - 1)
                continue;

            yield return new LoadoutKitPick(part[..split], part[(split + 1)..]);
        }
    }

    #endregion
}
