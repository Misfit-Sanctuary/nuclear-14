// #Cythisiax Added - Custom loadout kits. Players build a kit per character per role in the lobby,
// picking from that faction's kit list (same items and the same job and tier gates as the req
// vendors). It's saved here, and every pick gets checked against the list again before it's kept.
// When they spawn as that role they get a kit in their pocket, using it in hand unpacks the items.
// They're free extras, nothing is taken out of vendor stock. Items that came off the list since they
// saved just get left out. Factions set to swap gear (the Brotherhood) get their picked clothing put on in
// place of what the role spawns wearing instead, whatever was inside the old piece moves into the new one
// or their bag, and anything that fell off with it, like the ID and belt with a uniform, goes back on.
// Picking a primary or secondary there also takes away the rank weapon kit, they get the weapons they
// picked instead, with the ammo from whichever of the faction's rank kit sets each weapon comes in, their
// own rank's sets first. The first weapon also brings that set's gauze, stimpak and food, but never its
// armor, clothing or grenades.

using System.Linq;
using System.Threading.Tasks;
using Content.Server.Database;
using Content.Server.GameTicking;
using Content.Shared._Misfits.LoadoutKit;
using Content.Shared.Clothing.Components;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction.Events;
using Content.Shared.Inventory;
using Content.Shared.Popups;
using Content.Shared.Roles;
using Content.Server.Explosion.Components;
using Content.Server.Power.Components;
using Content.Shared.Explosion.Components;
using Content.Server.Storage.Components;
using Content.Server.UndecidedLoadout.Components;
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
    [Dependency] private readonly SharedPopupSystem _popup = default!;
    [Dependency] private readonly SharedContainerSystem _container = default!;
    [Dependency] private readonly SharedStorageSystem _storage = default!;
    [Dependency] private readonly IComponentFactory _factory = default!;

    // more than every slot filled is never a real kit
    private const int MaxPicks = 40;

    private static readonly string[] PocketSlots = { "pocket1", "pocket2" };

    public override void Initialize()
    {
        SubscribeNetworkEvent<RequestLoadoutKitEvent>(OnRequest);
        SubscribeNetworkEvent<SaveLoadoutKitEvent>(OnSave);
        SubscribeLocalEvent<PlayerSpawnCompleteEvent>(OnPlayerSpawnComplete);
        SubscribeLocalEvent<CustomLoadoutKitComponent, UseInHandEvent>(OnUseInHand);
    }

    private async void OnRequest(RequestLoadoutKitEvent ev, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (LoadoutKitPrototype.ForJob(_proto, ev.Job) is not { } kit)
            return;

        var picks = await LoadPicks(session, ev.CharacterName, ev.Job, kit);
        RaiseNetworkEvent(new LoadoutKitStateEvent(ev.CharacterName, ev.Job, picks, false), session);
    }

    private async void OnSave(SaveLoadoutKitEvent ev, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (string.IsNullOrWhiteSpace(ev.CharacterName)
            || LoadoutKitPrototype.ForJob(_proto, ev.Job) is not { } kit)
            return;

        if (ev.Picks.Count > MaxPicks || !kit.IsValid(ev.Job, ev.Picks))
        {
            // send back what's really saved so the window doesn't show a kit that was turned down
            var current = await LoadPicks(session, ev.CharacterName, ev.Job, kit);
            RaiseNetworkEvent(new LoadoutKitStateEvent(ev.CharacterName, ev.Job, current, false), session);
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

        RaiseNetworkEvent(new LoadoutKitStateEvent(ev.CharacterName, ev.Job, ev.Picks.ToList(), true), session);
    }

    private async void OnPlayerSpawnComplete(PlayerSpawnCompleteEvent args)
    {
        if (args.JobId == null
            || !_proto.HasIndex<JobPrototype>(args.JobId)
            || LoadoutKitPrototype.ForJob(_proto, args.JobId) is not { } kit)
            return;

        var mob = args.Mob;
        var picks = await LoadPicks(args.Player, args.Profile.Name, args.JobId, kit);
        if (picks.Count == 0 || TerminatingOrDeleted(mob))
            return;

        if (kit.SwapStartingGear)
        {
            // uniform first so whatever hangs off it gets put back onto the new one
            foreach (var pick in picks.OrderByDescending(p => kit.TryGetSlot(p.Slot, out var s) && s.EquipSlot == "jumpsuit").ToList())
            {
                if (kit.TryGetSlot(pick.Slot, out var slot) && slot.EquipSlot is { } equipSlot
                    && SwapWorn(mob, equipSlot, pick.Item))
                    picks.Remove(pick);
            }

            if (picks.Count == 0)
                return;
        }

        var items = picks.Where(p => p.Item != LoadoutKitPick.Empty).Select(p => new EntProtoId(p.Item)).ToList();

        if (kit.SwapStartingGear)
        {
            var weapons = picks
                .Where(p => kit.TryGetSlot(p.Slot, out var s) && s.Column == LoadoutKitColumn.Weapons)
                .Select(p => p.Item)
                .ToList();

            if (weapons.Count > 0)
            {
                RemoveRankKit(mob);
                items.AddRange(WeaponSupplies(weapons, args.JobId, kit));
            }
        }

        var kitItem = Spawn(kit.KitItem, _transform.GetMapCoordinates(mob));
        var comp = EnsureComp<CustomLoadoutKitComponent>(kitItem);
        comp.Items = items;

        var placed = false;
        foreach (var slot in PocketSlots)
        {
            if (_inventory.TryEquip(mob, kitItem, slot, silent: true))
            {
                placed = true;
                break;
            }
        }

        if (!placed && !_hands.TryPickupAnyHand(mob, kitItem))
            _transform.DropNextTo(kitItem, mob);

        _popup.PopupEntity(Loc.GetString("loadout-kit-spawned"), mob, mob);
    }

    // Puts the picked item on in place of whatever's in that spot. Gives up and leaves the old one on when
    // the new one can't be worn, it goes in the pocket kit instead then. An empty pick just takes the old
    // one off, anything in it or hanging off it goes in the bag or their hands.
    private bool SwapWorn(EntityUid mob, string equipSlot, string item)
    {
        if (item == LoadoutKitPick.Empty)
            return StripWorn(mob, equipSlot);

        if (!_proto.HasIndex<EntityPrototype>(item) || !_inventory.TryGetSlots(mob, out var slots))
            return false;

        var coords = _transform.GetMapCoordinates(mob);
        var replacement = Spawn(item, coords);

        // what comes off along with it, worn in spots that need this one
        var hanging = new List<(string Slot, EntityUid Item)>();
        foreach (var def in slots)
        {
            if (def.DependsOn == equipSlot && _inventory.TryGetSlotEntity(mob, def.Name, out var dependent))
                hanging.Add((def.Name, dependent.Value));
        }

        EntityUid? old = null;
        if (_inventory.TryGetSlotEntity(mob, equipSlot, out _))
        {
            if (!_inventory.TryUnequip(mob, equipSlot, out old, silent: true, force: true))
            {
                Del(replacement);
                return false;
            }
        }

        if (!_inventory.TryEquip(mob, replacement, equipSlot, silent: true))
        {
            Del(replacement);
            if (old != null)
                _inventory.TryEquip(mob, old.Value, equipSlot, silent: true, force: true);
            PutBack(mob, hanging);
            return false;
        }

        PutBack(mob, hanging);

        if (old != null)
        {
            MoveContents(mob, old.Value, replacement);
            Del(old.Value);
        }

        return true;
    }

    private bool StripWorn(EntityUid mob, string equipSlot)
    {
        if (!_inventory.TryGetSlots(mob, out var slots))
            return false;

        if (!_inventory.TryGetSlotEntity(mob, equipSlot, out _))
            return true;

        var hanging = new List<(string Slot, EntityUid Item)>();
        foreach (var def in slots)
        {
            if (def.DependsOn == equipSlot && _inventory.TryGetSlotEntity(mob, def.Name, out var dependent))
                hanging.Add((def.Name, dependent.Value));
        }

        if (!_inventory.TryUnequip(mob, equipSlot, out var old, silent: true, force: true))
            return false;

        PutBack(mob, hanging);
        MoveContents(mob, old.Value, null);
        Del(old.Value);
        return true;
    }

    private void RemoveRankKit(EntityUid mob)
    {
        foreach (var slot in PocketSlots)
        {
            if (_inventory.TryGetSlotEntity(mob, slot, out var item) && HasComp<UndecidedLoadoutBackpackComponent>(item))
                Del(item.Value);
        }
    }

    // The ammo and supplies that come with each picked weapon in its usual rank kit set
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

        var result = new List<EntProtoId>();
        var first = true;
        foreach (var weapon in weapons)
        {
            if (FindSetKit(weapon, sets) is not { } kitItems)
                continue;

            foreach (var entry in kitItems)
            {
                if (entry.PrototypeId is not { } id || !_proto.TryIndex<EntityPrototype>(id, out var proto)
                    || IsWeapon(proto) || !IsAmmo(proto) && (!first || !IsSupply(proto)))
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

    private List<Content.Shared.Storage.EntitySpawnEntry>? FindSetKit(string weapon, List<string> sets)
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

    // whatever was inside the old piece goes into the new one, or the bag, or their hands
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

                if (to == null || !_storage.Insert(to.Value, inside, out _, playSound: false))
                    Stash(mob, inside);
            }
        }
    }

    private void Stash(EntityUid mob, EntityUid item)
    {
        if (_inventory.TryGetSlotEntity(mob, "back", out var bag) && _storage.Insert(bag.Value, item, out _, playSound: false))
            return;

        if (!_hands.TryPickupAnyHand(mob, item))
            _transform.DropNextTo(item, mob);
    }

    private void OnUseInHand(Entity<CustomLoadoutKitComponent> ent, ref UseInHandEvent args)
    {
        if (args.Handled)
            return;

        args.Handled = true;
        var user = args.User;
        var coords = _transform.GetMapCoordinates(user);

        // empty the hand the kit is in first so the first item can land there
        _hands.TryDrop(user, ent.Owner, checkActionBlocker: false);

        foreach (var item in ent.Comp.Items)
        {
            if (!_proto.HasIndex<EntityPrototype>(item))
                continue;

            var spawned = Spawn(item, coords);
            if (!_hands.TryPickupAnyHand(user, spawned))
                _transform.DropNextTo(spawned, user);
        }

        _popup.PopupEntity(Loc.GetString("loadout-kit-unpacked"), user, user);
        ent.Comp.Items.Clear();
        QueueDel(ent.Owner);
    }

    private async Task<List<LoadoutKitPick>> LoadPicks(ICommonSession session, string characterName, string job, LoadoutKitPrototype kit)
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

        // keep only what's still on the list, and never more than a slot holds
        var result = new List<LoadoutKitPick>();
        var counts = new Dictionary<string, int>();
        foreach (var pick in Read(row.Items))
        {
            if (!kit.TryGetSlot(pick.Slot, out var slot)
                || counts.GetValueOrDefault(pick.Slot) >= slot.Count
                || !kit.Allows(job, pick.Slot, pick.Item))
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
}
