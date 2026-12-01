// #Cythisiax Added - Loadout sheet, laid out like a character sheet. The character stands in the middle
// wearing the role's gear with whatever clothing is picked swapped on, and the primary on their back or
// suit storage when it fits. The slots sit around them using the same slot pictures as the real
// inventory, head and face down the left, body down the right, primary and secondary under their feet
// like hands, and the misc pockets under that.
// Every slot can take one thing from either of two places. Faction gear is the role's own gear list
// (NCRA and so on), gear above their rank shows red. When the faction ranks gear by pin, it goes by the
// rank pin the character wears in that role. Loadout gear is the normal
// loadout list, it costs points from the character's budget and checks the same requirements it always
// has. Click a slot to see both lists for it, right click a slot to go back to the default. Picking a loadout item
// shows its name, description, tint and heirloom options above the list when the item allows them.
// Gear they can't take yet but can earn, more rank or more hours, sits there as a red tile and the
// mouse over says what it needs.
// The sheet only holds the picks, whoever opens it decides how they get saved.

using System.Linq;
using System.Numerics;
using Content.Client.Lobby;
using Content.Client.Players.PlayTimeTracking;
using Content.Client.UserInterface.Controls;
using Content.Shared._Misfits.LoadoutKit;
using Content.Shared._Misfits.Supporter;
using Content.Shared._NC.Sponsor;
using Content.Shared.Clothing.Components;
using Content.Shared.Clothing.Loadouts.Prototypes;
using Content.Shared.Clothing.Loadouts.Systems;
using Content.Shared.Customization.Systems;
using Content.Shared.Inventory;
using Content.Shared.Item;
using Content.Shared.Preferences;
using Content.Shared.Roles;
using Content.Shared.Weapons.Melee;
using Content.Shared.Weapons.Ranged.Components;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Configuration;
using Robust.Shared.Input;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Client._Misfits.LoadoutKit;

// one filled spot, either a faction gear item or a loadout pick, Entity is what gets drawn
public sealed record SheetPick(string Entity, string? KitItem, LoadoutPreference? Loadout);

public sealed class LoadoutSheet : BoxContainer
{
    private static readonly string[] WeaponPreviewSlots = { "suitstorage", "back" };

    private static readonly Dictionary<string, SlotFlags> EquipFlags = new()
    {
        ["head"] = SlotFlags.HEAD,
        ["eyes"] = SlotFlags.EYES,
        ["mask"] = SlotFlags.MASK,
        ["neck"] = SlotFlags.NECK,
        ["ears"] = SlotFlags.EARS,
        ["back"] = SlotFlags.BACK,
        ["jumpsuit"] = SlotFlags.INNERCLOTHING,
        ["outerClothing"] = SlotFlags.OUTERCLOTHING,
        ["gloves"] = SlotFlags.GLOVES,
        ["belt"] = SlotFlags.BELT,
        ["shoes"] = SlotFlags.FEET,
    };

    public readonly JobPrototype Job;

    private static readonly Color RankLockColor = Color.FromHex("#ff5555");
    private static readonly Color RankLockTint = new(1f, 0.45f, 0.45f, 0.85f);
    private static readonly Color RankLockFill = Color.FromHex("#5a1c1c");
    private static readonly Color PerkSlotTint = Color.FromHex("#9be89b"); // #Cythisiax Added - a perk slot the character has unlocked // #Cythisiax Edited - locked tiles fill red instead of a tint

    public event Action? KitChanged;
    public event Action? LoadoutChanged;

    private readonly IEntityManager _entities;
    private readonly IPrototypeManager _prototypes;
    private readonly IComponentFactory _factory;
    private readonly IConfigurationManager _cfg;
    private readonly JobRequirementsManager _jobRequirements;
    private readonly ISharedSponsorManager _sponsors;
    private readonly CharacterRequirementsSystem _requirements;
    private readonly LobbyUIController _lobby;

    private readonly LoadoutKitPrototype _layout;
    private readonly LoadoutKitPrototype? _kit;
    private readonly HumanoidCharacterProfile? _profile;
    private readonly int _budget;
    private readonly bool _includeLoadouts;

    // what's picked, each slot holds as many as its count, null is an empty spot
    private readonly Dictionary<string, SheetPick?[]> _picks = new();
    private readonly List<(string Slot, int Index, SlotButton Button)> _slotButtons = new();
    private readonly Dictionary<SlotButton, EntityUid> _slotIcons = new();

    // every normal loadout that fits on the sheet and the slot it lands in
    private readonly List<(LoadoutPrototype Proto, string Slot)> _loadouts = new();

    // older loadout picks with no room on the sheet, a full set of pockets and so on, kept so saving
    // doesn't quietly throw them away
    private readonly List<LoadoutPreference> _overflow = new();
    private readonly BoxContainer _overflowRow;
    private readonly Label _overflowLabel;

    private readonly SpriteView _preview;
    private readonly Label _pickerTitle;
    private readonly Label _points;
    private readonly BoxContainer _extras;
    private readonly LineEdit _search;
    private readonly BoxContainer _lists;

    private EntityUid _dummy;
    private string _selectedSlot = string.Empty;

    // the rank pin the character wears in this role, the faction gear list goes by it when the kit ranks
    // gear by pin, set it before the lists are drawn
    public string? Pin
    {
        get => _pin;
        set
        {
            if (_pin == value)
                return;

            _pin = value;
            if (_selectedSlot.Length > 0)
                RebuildLists();
        }
    }

    private string? _pin;
    private int _selectedIndex;

    public LoadoutSheet(
        JobPrototype job,
        HumanoidCharacterProfile? profile,
        LoadoutKitPrototype layout,
        LoadoutKitPrototype? kit,
        bool includeLoadouts,
        int budget)
    {
        _entities = IoCManager.Resolve<IEntityManager>();
        _prototypes = IoCManager.Resolve<IPrototypeManager>();
        _factory = IoCManager.Resolve<IComponentFactory>();
        _cfg = IoCManager.Resolve<IConfigurationManager>();
        _jobRequirements = IoCManager.Resolve<JobRequirementsManager>();
        _sponsors = IoCManager.Resolve<ISharedSponsorManager>();
        _requirements = _entities.System<CharacterRequirementsSystem>();
        _lobby = UserInterfaceManager.GetUIController<LobbyUIController>();

        Job = job;
        _profile = profile;
        _layout = layout;
        _kit = kit;
        _includeLoadouts = includeLoadouts;
        _budget = budget;

        Orientation = LayoutOrientation.Horizontal;
        SeparationOverride = 12;
        VerticalExpand = true;
        HorizontalExpand = true;

        foreach (var slot in layout.Slots)
            _picks[slot.Id] = new SheetPick?[Math.Max(1, slot.Count)];

        if (includeLoadouts)
            CollectLoadouts();

        // the character in the middle
        _preview = new SpriteView
        {
            Scale = new Vector2(6, 6),
            MinSize = new Vector2(240, 340),
            OverrideDirection = Direction.South,
            HorizontalAlignment = HAlignment.Center,
            VerticalAlignment = VAlignment.Center,
            VerticalExpand = true,
        };

        var rotateLeft = new Button { Text = "◀", StyleClasses = { "OpenRight" } };
        var rotateRight = new Button { Text = "▶", StyleClasses = { "OpenLeft" } };
        rotateLeft.OnPressed += _ => Rotate(1);
        rotateRight.OnPressed += _ => Rotate(-1);

        var center = new BoxContainer
        {
            Orientation = LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 4,
            Children =
            {
                new PanelContainer
                {
                    VerticalExpand = true,
                    PanelOverride = new StyleBoxFlat { BackgroundColor = Color.FromHex("#1b1b1f") },
                    Children = { _preview },
                },
                new BoxContainer
                {
                    Orientation = LayoutOrientation.Horizontal,
                    HorizontalAlignment = HAlignment.Center,
                    Children = { rotateLeft, rotateRight },
                },
                new Label
                {
                    Text = profile?.Name ?? Loc.GetString("loadout-kit-no-character"),
                    HorizontalAlignment = HAlignment.Center,
                },
            },
        };

        _overflowLabel = new Label { HorizontalExpand = true, ClipText = true, StyleClasses = { "LabelSubText" } };
        var overflowClear = new Button { Text = Loc.GetString("loadout-kit-clear") };
        overflowClear.OnPressed += _ =>
        {
            _overflow.Clear();
            RefreshAll();
            LoadoutChanged?.Invoke();
        };
        _overflowRow = new BoxContainer
        {
            Orientation = LayoutOrientation.Horizontal,
            SeparationOverride = 6,
            Visible = false,
            Children = { _overflowLabel, overflowClear },
        };

        var paperdoll = new BoxContainer
        {
            Orientation = LayoutOrientation.Vertical,
            MinWidth = 440,
            SeparationOverride = 8,
            Children =
            {
                new BoxContainer
                {
                    Orientation = LayoutOrientation.Horizontal,
                    VerticalExpand = true,
                    SeparationOverride = 8,
                    Children = { SlotColumn(LoadoutKitColumn.Left), center, SlotColumn(LoadoutKitColumn.Right) },
                },
                SlotRow(LoadoutKitColumn.Weapons),
                new Label
                {
                    Text = Loc.GetString("loadout-kit-slot-misc"),
                    HorizontalAlignment = HAlignment.Center,
                    StyleClasses = { "LabelSubText" },
                },
                SlotRow(LoadoutKitColumn.Misc),
                _overflowRow,
            },
        };

        // the lists for the picked slot
        _pickerTitle = new Label { StyleClasses = { "LabelHeading" } };
        _points = new Label { Visible = includeLoadouts, StyleClasses = { "LabelSubText" } };
        _extras = new BoxContainer { Orientation = LayoutOrientation.Vertical, SeparationOverride = 4, Visible = false };
        _search = new LineEdit { PlaceHolder = Loc.GetString("loadout-kit-search"), HorizontalExpand = true };
        _search.OnTextChanged += _ => RebuildLists();
        _lists = new BoxContainer { Orientation = LayoutOrientation.Vertical, SeparationOverride = 6 };

        var pickerColumn = new BoxContainer
        {
            Orientation = LayoutOrientation.Vertical,
            HorizontalExpand = true,
            SeparationOverride = 6,
            Children =
            {
                new BoxContainer
                {
                    Orientation = LayoutOrientation.Horizontal,
                    Children = { _pickerTitle, new Control { HorizontalExpand = true }, _points },
                },
                _extras,
                _search,
                new ScrollContainer
                {
                    VerticalExpand = true,
                    HScrollEnabled = false,
                    Children = { _lists },
                },
            },
        };

        AddChild(paperdoll);
        AddChild(pickerColumn);

        if (profile != null)
        {
            _dummy = _lobby.LoadProfileEntity(profile, false, false);
            _preview.SetEntity(_dummy);
        }

        if (layout.Slots.FirstOrDefault(s => s.Column == LoadoutKitColumn.Weapons) is { } first)
            SelectSlot(first.Id, 0);
        else if (layout.Slots.Count > 0)
            SelectSlot(layout.Slots[0].Id, 0);

        RefreshAll();
    }

    protected override void ExitedTree()
    {
        base.ExitedTree();
        DeleteEntities();
    }

    #region Picks in and out

    public List<LoadoutKitPick> KitPicks()
    {
        var result = new List<LoadoutKitPick>();
        foreach (var (slot, spots) in _picks)
        {
            foreach (var pick in spots)
            {
                if (pick?.KitItem is { } item)
                    result.Add(new LoadoutKitPick(slot, item));
            }
        }

        return result;
    }

    public List<LoadoutPreference> LoadoutPicks()
    {
        var result = new List<LoadoutPreference>();
        foreach (var spots in _picks.Values)
        {
            foreach (var pick in spots)
            {
                if (pick?.Loadout is { } loadout)
                    result.Add(loadout);
            }
        }

        result.AddRange(_overflow);
        return result;
    }

    // Kit picks from the server, they fill whatever spots the loadout picks left open
    public void SetKitPicks(IReadOnlyList<LoadoutKitPick> picks)
    {
        foreach (var spots in _picks.Values)
        {
            for (var i = 0; i < spots.Length; i++)
            {
                if (spots[i]?.KitItem != null)
                    spots[i] = null;
            }
        }

        foreach (var pick in picks)
        {
            if (!_picks.TryGetValue(pick.Slot, out var spots))
                continue;

            var free = Array.IndexOf(spots, null);
            if (free >= 0)
                spots[free] = new SheetPick(pick.Item, pick.Item, null);
        }

        RefreshAll();
    }

    public void SetLoadoutPicks(IEnumerable<LoadoutPreference> picks)
    {
        foreach (var spots in _picks.Values)
        {
            for (var i = 0; i < spots.Length; i++)
            {
                if (spots[i]?.Loadout != null)
                    spots[i] = null;
            }
        }

        _overflow.Clear();
        foreach (var original in picks)
        {
            // own copy, the name and tint boxes change it directly and the saved character mustn't change with it
            var pick = new LoadoutPreference(original.LoadoutName, original.CustomName, original.CustomDescription,
                original.CustomColorTint, original.CustomHeirloom, Job.ID) { Selected = true };

            var found = _loadouts.FirstOrDefault(l => l.Proto.ID == pick.LoadoutName);
            if (found.Proto == null || !_picks.TryGetValue(found.Slot, out var spots))
            {
                _overflow.Add(pick);
                continue;
            }

            // a kit item in the way gives up its spot, the loadout pick was there first
            var free = Array.IndexOf(spots, null);
            if (free < 0)
                free = Array.FindIndex(spots, p => p?.Loadout == null);

            if (free >= 0)
                spots[free] = new SheetPick(found.Proto.Items[0], null, pick);
            else
                _overflow.Add(pick);
        }

        RefreshAll();
    }

    public void ClearAll()
    {
        var hadKit = KitPicks().Count > 0;
        var hadLoadout = LoadoutPicks().Count > 0;
        foreach (var spots in _picks.Values)
            Array.Fill(spots, null);
        _overflow.Clear();

        RefreshAll();
        if (hadKit)
            KitChanged?.Invoke();
        if (hadLoadout)
            LoadoutChanged?.Invoke();
    }

    #endregion

    #region Slots

    private BoxContainer SlotColumn(LoadoutKitColumn column)
    {
        var box = new BoxContainer
        {
            Orientation = LayoutOrientation.Vertical,
            SeparationOverride = 4,
            VerticalAlignment = VAlignment.Top,
        };

        foreach (var slot in _layout.Slots.Where(s => s.Column == column))
        {
            for (var i = 0; i < Math.Max(1, slot.Count); i++)
                box.AddChild(BuildSlot(slot, i));
        }

        return box;
    }

    private BoxContainer SlotRow(LoadoutKitColumn column)
    {
        var box = new BoxContainer
        {
            Orientation = LayoutOrientation.Horizontal,
            SeparationOverride = 4,
            HorizontalAlignment = HAlignment.Center,
        };

        foreach (var slot in _layout.Slots.Where(s => s.Column == column))
        {
            for (var i = 0; i < Math.Max(1, slot.Count); i++)
                box.AddChild(BuildSlot(slot, i));
        }

        return box;
    }

    private SlotButton BuildSlot(LoadoutKitSlot slot, int index)
    {
        var button = new SlotButton
        {
            ButtonTexturePath = "Slots/" + slot.Icon,
            FullButtonTexturePath = "SlotBackground",
            SlotName = slot.Id + index,
        };

        button.Pressed += (args, _) =>
        {
            // #Cythisiax Added - a perk slot without the perk can't be picked, the red and the mouse over say why
            if (SlotPerkMissing(slot))
            {
                args.Handle();
                return;
            }

            if (args.Function == EngineKeyFunctions.UIClick)
            {
                SelectSlot(slot.Id, index);
                args.Handle();
            }
            else if (args.Function == EngineKeyFunctions.UIRightClick)
            {
                SelectSlot(slot.Id, index);
                SetSpot(null);
                args.Handle();
            }
        };

        _slotButtons.Add((slot.Id, index, button));
        return button;
    }

    // #Cythisiax Added - whether the character is missing the perk this slot needs
    private bool SlotPerkMissing(LoadoutKitSlot slot)
    {
        return slot.Trait is { } trait && (_profile == null || !_profile.TraitPreferences.Contains(trait));
    }

    private void SelectSlot(string slot, int index)
    {
        _selectedSlot = slot;
        _selectedIndex = index;

        foreach (var (slotId, i, button) in _slotButtons)
            button.Highlight = slotId == slot && i == index;

        var slotName = _layout.TryGetSlot(slot, out var proto) ? Loc.GetString(proto.Name) : slot;
        _pickerTitle.Text = Loc.GetString("loadout-kit-pick-for", ("slot", slotName));
        RebuildExtras();
        RebuildLists();
    }

    #endregion

    #region Lists

    private void RebuildLists()
    {
        _lists.RemoveAllChildren();
        if (string.IsNullOrEmpty(_selectedSlot))
            return;

        var current = _picks[_selectedSlot][_selectedIndex];
        var filter = _search.Text.Trim();

        var top = new GridContainer { Columns = 4, HSeparationOverride = 4, VSeparationOverride = 4 };
        // faction roles get two choices on worn spots, keep what the role normally wears or wear nothing there
        if (_kit != null && _layout.TryGetSlot(_selectedSlot, out var worn) && worn.EquipSlot != null)
        {
            top.AddChild(BuildTile(null, Loc.GetString("loadout-kit-default"), null, true, current == null,
                Loc.GetString("loadout-sheet-default-tooltip"), () => SetSpot(null)));
            var nothingPicked = current?.KitItem == LoadoutKitPick.Empty;
            var nothing = BuildTile(null, Loc.GetString("loadout-kit-none"), null, true, nothingPicked,
                Loc.GetString("loadout-sheet-nothing-tooltip"),
                () => SetSpot(new SheetPick(LoadoutKitPick.Empty, LoadoutKitPick.Empty, null)));

            // picked Nothing shows red like the empty slot, not the usual green
            if (nothingPicked && nothing is ContainerButton nothingButton)
                nothingButton.StyleBoxOverride = new StyleBoxFlat { BackgroundColor = Color.FromHex("#7a2424") };

            top.AddChild(nothing);
        }
        else
        {
            top.AddChild(BuildTile(null, Loc.GetString("loadout-kit-none"), null, true, current == null, null, () => SetSpot(null)));
        }
        _lists.AddChild(top);

        // faction gear, what the role spawns with
        if (_kit != null)
        {
            var grid = NewGrid();
            // #Cythisiax Edited - hand in role hours for gear that needs them
            foreach (var (id, tier, allowed, hours, tracker) in _kit.EntriesFor(Job.ID, _selectedSlot, Pin, _jobRequirements.GetRawPlayTimeTrackers()))
            {
                var name = ItemName(id);
                if (filter.Length > 0 && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    continue;

                // #Cythisiax Edited - gear they can't take yet goes red, the mouse over says what it needs
                var level = _kit.LevelFor(Job.ID, Pin);
                string? rankLock = null;
                if (!allowed)
                {
                    var needs = new List<string>();
                    if (tier > level)
                        needs.Add(Loc.GetString("loadout-kit-tier-locked"));
                    if (hours > 0)
                        needs.Add(Loc.GetString("loadout-kit-hours-locked", ("hours", hours), ("role", TrackerName(tracker))));
                    rankLock = string.Join("\n", needs);
                }
                var item = id.Id;
                grid.AddChild(BuildTile(id, name, null, allowed, current?.KitItem == item,
                    rankLock == null ? name : $"{name}\n{rankLock}",
                    () => SetSpot(new SheetPick(item, item, null)), rankLock));
            }

            AddSection(Loc.GetString("loadout-sheet-faction-gear"), grid);
        }

        // normal loadouts, cost points and check requirements
        if (_includeLoadouts && _profile != null)
        {
            var grid = NewGrid();
            var others = LoadoutPicks().Where(p => !ReferenceEquals(p, current?.Loadout)).ToList();
            var view = _profile.WithRoleLoadout(Job.ID, others, _prototypes).ForRoleLoadout(Job.ID, _prototypes);
            var remaining = _budget - others.Sum(p => LoadoutCost(p.LoadoutName));

            // #Cythisiax Added - gear the faction list already has isn't shown again down here
            var factionItems = new HashSet<string>();
            if (_kit != null)
            {
                foreach (var entry in _kit.EntriesFor(Job.ID, _selectedSlot, Pin, _jobRequirements.GetRawPlayTimeTrackers()))
                    factionItems.Add(entry.Item1.Id);
            }

            foreach (var (proto, slot) in _loadouts)
            {
                if (slot != _selectedSlot)
                    continue;

                // #Cythisiax Added - unless it's the one already picked from here
                if (factionItems.Contains(proto.Items[0]) && current?.Loadout?.LoadoutName != proto.ID)
                    continue;

                var name = LoadoutName(proto);
                if (filter.Length > 0 && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    continue;

                var usable = _requirements.CheckRequirementsValid(
                    proto.Requirements, Job, view,
                    _jobRequirements.GetRawPlayTimeTrackers(), _jobRequirements.IsWhitelisted(),
                    proto, _entities, _prototypes, _cfg, _sponsors, out var reasons);

                // same as the old tab, gear this role and character can't take isn't shown, other factions' stuff and so on
                // #Cythisiax Edited - except gear that only needs more hours, that shows red with what it needs
                var picked = current?.Loadout?.LoadoutName == proto.ID;
                var timeLock = usable ? null : TimeLock(proto, view);
                if (!usable && !picked && timeLock == null)
                    continue;

                var affordable = proto.Cost <= remaining;
                var tooltip = timeLock != null ? $"{name}\n{timeLock}"
                    : affordable ? name : Loc.GetString("loadout-sheet-no-points");
                var loadoutProto = proto;
                grid.AddChild(BuildTile(new EntProtoId(proto.Items[0]), name, proto.Cost, usable && affordable, picked, tooltip,
                    () => SetSpot(new SheetPick(loadoutProto.Items[0], null,
                        new LoadoutPreference(loadoutProto.ID, job: Job.ID) { Selected = true })), timeLock));
            }

            AddSection(Loc.GetString("loadout-sheet-loadout-gear"), grid);
        }
    }

    // #Cythisiax Added - When a loadout fails only on hours played it can still be earned, so it's shown
    // locked with the reasons. Null when anything else blocks it, like the wrong faction or species.
    private string? TimeLock(LoadoutPrototype proto, HumanoidCharacterProfile view)
    {
        var playtime = _jobRequirements.GetRawPlayTimeTrackers();
        var whitelisted = _jobRequirements.IsWhitelisted();
        var reasons = new List<string>();
        foreach (var requirement in proto.Requirements)
        {
            if (_requirements.CheckRequirementsValid(new List<CharacterRequirement> { requirement }, Job, view,
                    playtime, whitelisted, proto, _entities, _prototypes, _cfg, _sponsors, out var why))
                continue;

            var earnable = !requirement.Inverted && requirement is CharacterPlaytimeRequirement
                or CharacterDepartmentTimeRequirement or CharacterOverallTimeRequirement;
            if (!earnable)
                return null;

            foreach (var reason in why)
                reasons.Add(FormattedMessage.FromMarkupPermissive(reason).ToString());
        }

        return reasons.Count == 0 ? null : string.Join("\n", reasons);
    }

    // the role a playtime tracker counts, for the mouse over
    private string TrackerName(string? tracker)
    {
        if (tracker == null)
            return string.Empty;

        foreach (var job in _prototypes.EnumeratePrototypes<JobPrototype>())
        {
            if (job.PlayTimeTracker == tracker)
                return job.LocalizedName;
        }

        return tracker;
    }

    private static GridContainer NewGrid()
    {
        return new GridContainer { Columns = 4, HSeparationOverride = 4, VSeparationOverride = 4 };
    }

    private void AddSection(string title, GridContainer grid)
    {
        _lists.AddChild(new Label { Text = title, StyleClasses = { "LabelSubText" }, Margin = new Thickness(0f, 6f, 0f, 0f) });
        if (grid.ChildCount == 0)
        {
            _lists.AddChild(new Label
            {
                Text = Loc.GetString("loadout-kit-empty-slot"),
                StyleClasses = { "LabelSubText" },
            });
            return;
        }

        _lists.AddChild(grid);
    }

    private Control BuildTile(EntProtoId? id, string name, int? cost, bool allowed, bool picked, string? tooltip, Action onPick, string? rankLock = null)
    {
        var icon = new EntityPrototypeView
        {
            Scale = new Vector2(2, 2),
            MinSize = new Vector2(64, 64),
            HorizontalAlignment = HAlignment.Center,
        };
        if (id != null)
            icon.SetPrototype(id);

        var box = new BoxContainer
        {
            Orientation = LayoutOrientation.Vertical,
            Margin = new Thickness(4f),
            Children =
            {
                icon,
                new Label
                {
                    Text = ShortName(name),
                    HorizontalExpand = true,
                    Align = Label.AlignMode.Center,
                    StyleClasses = { "LabelSubText" },
                },
            },
        };

        if (cost != null)
        {
            box.AddChild(new Label
            {
                Text = Loc.GetString("loadout-sheet-cost", ("cost", cost.Value)),
                HorizontalAlignment = HAlignment.Center,
                StyleClasses = { "LabelSubText" },
            });
        }

        // #Cythisiax Edited - locked tiles don't print the reason any more, the whole tile goes red and
        // the mouse over says what it needs, so nothing gets cut off
        var tile = new ContainerButton
        {
            ToggleMode = true,
            Pressed = picked,
            Disabled = !allowed,
            MinSize = new Vector2(132, 104),
            MaxWidth = 132,
            ToolTip = tooltip,
            StyleClasses = { ContainerButton.StyleClassButton },
            Modulate = rankLock != null ? Color.White : allowed ? Color.White : new Color(1f, 1f, 1f, 0.4f),
            Children = { box },
        };

        if (rankLock != null)
        {
            tile.StyleBoxOverride = new StyleBoxFlat
            {
                BackgroundColor = RankLockFill,
                BorderColor = RankLockColor,
                BorderThickness = new Thickness(1),
            };
        }

        tile.OnPressed += _ => onPick();
        return tile;
    }

    #endregion

    #region Extras

    // name, description, tint and heirloom for the loadout item in the selected spot
    private void RebuildExtras()
    {
        _extras.RemoveAllChildren();
        var pick = string.IsNullOrEmpty(_selectedSlot) ? null : _picks[_selectedSlot][_selectedIndex];
        if (pick?.Loadout is not { } loadout || !_prototypes.TryIndex<LoadoutPrototype>(loadout.LoadoutName, out var proto)
            || !(proto.CustomName || proto.CustomDescription || proto.CustomColorTint || proto.CanBeHeirloom))
        {
            _extras.Visible = false;
            return;
        }

        _extras.Visible = true;

        if (proto.CustomName)
        {
            var edit = new LineEdit
            {
                Text = loadout.CustomName ?? string.Empty,
                PlaceHolder = LoadoutName(proto),
                HorizontalExpand = true,
            };
            edit.OnTextChanged += args =>
            {
                loadout.CustomName = string.IsNullOrWhiteSpace(args.Text) ? null : args.Text;
                LoadoutChanged?.Invoke();
            };
            _extras.AddChild(Row(Loc.GetString("loadout-sheet-custom-name"), edit));
        }

        if (proto.CustomDescription)
        {
            var edit = new LineEdit
            {
                Text = loadout.CustomDescription ?? string.Empty,
                HorizontalExpand = true,
            };
            edit.OnTextChanged += args =>
            {
                loadout.CustomDescription = string.IsNullOrWhiteSpace(args.Text) ? null : args.Text;
                LoadoutChanged?.Invoke();
            };
            _extras.AddChild(Row(Loc.GetString("loadout-sheet-custom-description"), edit));
        }

        if (proto.CustomColorTint)
        {
            var tint = new CheckBox
            {
                Text = Loc.GetString("loadout-sheet-tint"),
                Pressed = loadout.CustomColorTint != null,
            };
            var sliders = new ColorSelectorSliders
            {
                Visible = loadout.CustomColorTint != null,
                Color = loadout.CustomColorTint != null ? Color.FromHex(loadout.CustomColorTint) : Color.White,
            };
            tint.OnToggled += args =>
            {
                sliders.Visible = args.Pressed;
                loadout.CustomColorTint = args.Pressed ? sliders.Color.ToHex() : null;
                LoadoutChanged?.Invoke();
            };
            sliders.OnColorChanged += color =>
            {
                loadout.CustomColorTint = color.ToHex();
                LoadoutChanged?.Invoke();
            };
            _extras.AddChild(tint);
            _extras.AddChild(sliders);
        }

        if (proto.CanBeHeirloom)
        {
            var heirloom = new CheckBox
            {
                Text = Loc.GetString("loadout-sheet-heirloom"),
                Pressed = loadout.CustomHeirloom == true,
            };
            heirloom.OnToggled += args =>
            {
                loadout.CustomHeirloom = args.Pressed ? true : null;
                LoadoutChanged?.Invoke();
            };
            _extras.AddChild(heirloom);
        }
    }

    private static BoxContainer Row(string label, Control control)
    {
        return new BoxContainer
        {
            Orientation = LayoutOrientation.Horizontal,
            SeparationOverride = 6,
            Children = { new Label { Text = label, MinWidth = 90 }, control },
        };
    }

    #endregion

    #region Changes

    private void SetSpot(SheetPick? pick)
    {
        if (string.IsNullOrEmpty(_selectedSlot))
            return;

        var spots = _picks[_selectedSlot];
        var old = spots[_selectedIndex];
        spots[_selectedIndex] = pick;

        var kitChanged = old?.KitItem != null || pick?.KitItem != null;
        var loadoutChanged = old?.Loadout != null || pick?.Loadout != null;

        // filling a misc pocket moves on to the next empty one, so stacking up stimpaks is quick
        if (pick != null && spots.Length > 1)
        {
            var next = Array.IndexOf(spots, null);
            if (next >= 0)
                _selectedIndex = next;
        }

        RefreshAll();
        SelectSlot(_selectedSlot, _selectedIndex);

        if (kitChanged)
            KitChanged?.Invoke();
        if (loadoutChanged)
            LoadoutChanged?.Invoke();
    }

    private void RefreshAll()
    {
        RefreshSlots();
        RefreshOverflow();
        RefreshPoints();
        RefreshPreview();
        RebuildExtras();
        RebuildLists();
    }

    private void RefreshOverflow()
    {
        _overflowRow.Visible = _overflow.Count > 0;
        if (_overflow.Count == 0)
            return;

        var names = _overflow.Select(p => _prototypes.TryIndex<LoadoutPrototype>(p.LoadoutName, out var proto)
            ? LoadoutName(proto)
            : p.LoadoutName);
        _overflowLabel.Text = Loc.GetString("loadout-sheet-overflow", ("items", string.Join(", ", names)));
        _overflowLabel.ToolTip = _overflowLabel.Text;
    }

    private void RefreshPoints()
    {
        if (!_includeLoadouts)
            return;

        var used = LoadoutPicks().Sum(p => LoadoutCost(p.LoadoutName));
        _points.Text = Loc.GetString("loadout-sheet-points", ("points", _budget - used), ("max", _budget));
    }

    private void RefreshSlots()
    {
        foreach (var (slot, index, button) in _slotButtons)
        {
            if (_slotIcons.Remove(button, out var old))
                _entities.DeleteEntity(old);

            if (_picks[slot][index] is { } pick && _prototypes.HasIndex<EntityPrototype>(pick.Entity))
            {
                var icon = _entities.SpawnEntity(pick.Entity, MapCoordinates.Nullspace);
                _slotIcons[button] = icon;
                button.SetEntity(icon);
            }
            else
            {
                button.SetEntity(null);
            }

            // a spot picked to be left empty goes red so it doesn't look like the role's normal gear
            var empty = _picks[slot][index]?.KitItem == LoadoutKitPick.Empty;
            button.Modulate = empty ? RankLockTint : Color.White;
            button.ToolTip = empty ? Loc.GetString("loadout-sheet-nothing-tooltip") : null;

            // #Cythisiax Added - a perk slot goes red without the perk and green with it
            if (_layout.TryGetSlot(slot, out var slotDef) && slotDef.Trait is { } trait)
            {
                var perk = Loc.GetString($"trait-name-{trait}");
                var missing = SlotPerkMissing(slotDef);
                button.Modulate = missing || empty ? RankLockTint : PerkSlotTint;
                button.ToolTip = missing
                    ? Loc.GetString("loadout-sheet-perk-needed", ("perk", perk))
                    : empty ? button.ToolTip : Loc.GetString("loadout-sheet-perk-owned", ("perk", perk));
            }
        }
    }

    // Role gear first, then every picked piece of clothing swapped into its spot, then the primary on
    // the suit storage or back when it fits there
    private void RefreshPreview()
    {
        if (_profile == null || !_entities.EntityExists(_dummy))
            return;

        var inventory = _entities.System<InventorySystem>();
        _lobby.RemoveDummyClothes(_dummy);
        _lobby.GiveDummyJobClothes(_dummy, Job, _profile);

        foreach (var slot in _layout.Slots)
        {
            if (slot.EquipSlot is not { } equipSlot || _picks[slot.Id][0] is not { } pick)
                continue;

            var empty = pick.KitItem == LoadoutKitPick.Empty;
            if (!empty && !_prototypes.HasIndex<EntityPrototype>(pick.Entity))
                continue;

            if (inventory.TryUnequip(_dummy, equipSlot, out var old, silent: true, force: true, reparent: false))
                _entities.DeleteEntity(old.Value);

            if (empty)
                continue;

            var spawned = _entities.SpawnEntity(pick.Entity, MapCoordinates.Nullspace);
            if (!inventory.TryEquip(_dummy, spawned, equipSlot, silent: true, force: true))
                _entities.DeleteEntity(spawned);
        }

        if (_layout.WeaponSlot(LoadoutKitWeapon.Primary) is { } primarySlot // #Cythisiax Edited - the slot says it's the primary
            && _picks.TryGetValue(primarySlot, out var primary) && primary[0] is { } weapon
            && _prototypes.HasIndex<EntityPrototype>(weapon.Entity))
        {
            var spawned = _entities.SpawnEntity(weapon.Entity, MapCoordinates.Nullspace);
            var worn = false;
            foreach (var slot in WeaponPreviewSlots)
            {
                if (inventory.TryGetSlotEntity(_dummy, slot, out _))
                    continue;

                if (inventory.TryEquip(_dummy, spawned, slot, silent: true))
                {
                    worn = true;
                    break;
                }
            }

            if (!worn)
                _entities.DeleteEntity(spawned);
        }
    }

    private void Rotate(int step)
    {
        var dir = (int) (_preview.OverrideDirection ?? Direction.South) / 2;
        _preview.OverrideDirection = (Direction) (((dir + step) % 4 + 4) % 4 * 2);
    }

    private void DeleteEntities()
    {
        foreach (var icon in _slotIcons.Values)
            _entities.DeleteEntity(icon);
        _slotIcons.Clear();

        if (_entities.EntityExists(_dummy))
            _entities.DeleteEntity(_dummy);
        _dummy = EntityUid.Invalid;
    }

    #endregion

    #region Loadout list

    // Works out which slot each normal loadout goes in. Guns and melee go in the hands, big ones as the
    // primary and small ones as the secondary. Clothing goes where it's worn, everything else in misc.
    private void CollectLoadouts()
    {
        var miscSlot = _layout.Slots.FirstOrDefault(s => s.Column == LoadoutKitColumn.Misc)?.Id;
        var large = _prototypes.TryIndex<ItemSizePrototype>("Large", out var largeSize) ? largeSize.Weight : int.MaxValue;

        foreach (var proto in _prototypes.EnumeratePrototypes<LoadoutPrototype>())
        {
            if (proto.Items.Count == 0
                || proto.ID == HumanoidCharacterProfile.RoleLoadoutMarker
                || proto.SupporterTier != SupporterTier.None
                || !_prototypes.TryIndex<EntityPrototype>(proto.Items[0], out var item))
                continue;

            string? slot = null;
            if (item.TryComp<GunComponent>(out _, _factory) || item.TryComp<MeleeWeaponComponent>(out _, _factory))
            {
                var big = item.TryComp<ItemComponent>(out var itemComp, _factory)
                    && _prototypes.TryIndex(itemComp.Size, out var size)
                    && size.Weight >= large;
                slot = _layout.WeaponSlot(big ? LoadoutKitWeapon.Primary : LoadoutKitWeapon.Secondary); // #Cythisiax Edited - the slot says which weapon it holds
            }
            else if (item.TryComp<ClothingComponent>(out var clothing, _factory))
            {
                foreach (var candidate in _layout.Slots)
                {
                    if (candidate.EquipSlot is { } equip
                        && EquipFlags.TryGetValue(equip, out var flags)
                        && (clothing.Slots & flags) != 0)
                    {
                        slot = candidate.Id;
                        break;
                    }
                }
            }

            slot ??= miscSlot;
            if (slot != null)
                _loadouts.Add((proto, slot));
        }

        _loadouts.Sort((a, b) => string.Compare(LoadoutName(a.Proto), LoadoutName(b.Proto), StringComparison.CurrentCultureIgnoreCase));
    }

    private int LoadoutCost(string id)
    {
        return _prototypes.TryIndex<LoadoutPrototype>(id, out var proto) ? proto.Cost : 0;
    }

    private string LoadoutName(LoadoutPrototype proto)
    {
        return Loc.TryGetString($"loadout-name-{proto.ID}", out var name)
            ? name
            : ItemName(proto.Items[0]);
    }

    #endregion

    // long names go over two lines, anything past that gets cut with dots, the full name is in the tooltip
    private static string ShortName(string name)
    {
        const int width = 15;
        const int maxLines = 2;
        var lines = new List<string>();
        var line = string.Empty;
        foreach (var word in name.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = line.Length == 0 ? word : line + " " + word;
            if (next.Length <= width)
            {
                line = next;
                continue;
            }

            if (line.Length > 0)
                lines.Add(line);
            line = word;
        }

        if (line.Length > 0)
            lines.Add(line);

        var cut = lines.Count > maxLines;
        if (cut)
            lines = lines.GetRange(0, maxLines);

        for (var i = 0; i < lines.Count; i++)
        {
            var last = i == lines.Count - 1;
            if (lines[i].Length > width || last && cut)
                lines[i] = lines[i][..Math.Min(lines[i].Length, width - 1)].TrimEnd() + "…";
        }

        return string.Join("\n", lines);
    }

    private string ItemName(string id)
    {
        return _prototypes.TryIndex<EntityPrototype>(id, out var proto) ? proto.Name : id;
    }

}
