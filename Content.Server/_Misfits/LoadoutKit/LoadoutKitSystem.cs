// #Cythisiax Added - Custom loadout kits. Players build a kit per character per role in the lobby,
// picking from that faction's kit list (same items and the same job and tier gates as the req
// vendors). It's saved here, and every pick gets checked against the list again before it's kept.
// When they spawn as that role they get a kit in their pocket, using it in hand unpacks the items.
// They're free extras, nothing is taken out of vendor stock. Items that came off the list since they
// saved just get left out.

using System.Linq;
using System.Threading.Tasks;
using Content.Server.Database;
using Content.Server.GameTicking;
using Content.Shared._Misfits.LoadoutKit;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction.Events;
using Content.Shared.Inventory;
using Content.Shared.Popups;
using Content.Shared.Roles;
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

        var kitItem = Spawn(kit.KitItem, _transform.GetMapCoordinates(mob));
        var comp = EnsureComp<CustomLoadoutKitComponent>(kitItem);
        comp.Items = picks.Select(p => new EntProtoId(p.Item)).ToList();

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
                || !kit.ItemsFor(job, pick.Slot).Contains(pick.Item))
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
