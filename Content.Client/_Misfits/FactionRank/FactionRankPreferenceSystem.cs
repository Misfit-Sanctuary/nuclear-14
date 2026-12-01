// #Cythisiax Added - Faction rank picker on the client. Asks the server which rank pins a character
// has unlocked and sends the player's pick back. The lobby job list reads from here to draw the rank
// dropdown next to NCR and Enclave jobs, and so does the latejoin menu, so a player can switch rank
// right before they drop in mid-round.

using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Content.Shared._Misfits.FactionRank;
using Content.Shared.Roles;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Client._Misfits.FactionRank;

public sealed class FactionRankPreferenceSystem : EntitySystem
{
    [Dependency] private readonly IGameTiming _timing = default!;
    [Dependency] private readonly IPrototypeManager _prototypes = default!; // #Cythisiax Added - tier rank order
    [Dependency] private readonly IComponentFactory _componentFactory = default!; // #Cythisiax Added - tier rank order

    // playtime keeps ticking so the cached list goes stale, ask again after this long
    private static readonly TimeSpan CacheTime = TimeSpan.FromMinutes(1);

    private readonly Dictionary<string, (FactionRankOptionsEvent Options, TimeSpan Received)> _options = new();
    private readonly HashSet<string> _requested = new();

    public event Action<string>? OptionsUpdated;

    public override void Initialize()
    {
        SubscribeNetworkEvent<FactionRankOptionsEvent>(OnOptions);
    }

    private void OnOptions(FactionRankOptionsEvent ev)
    {
        _options[ev.CharacterName] = (ev, _timing.RealTime);
        _requested.Remove(ev.CharacterName);
        OptionsUpdated?.Invoke(ev.CharacterName);
    }

    public bool TryGetOptions(string characterName, [NotNullWhen(true)] out FactionRankOptionsEvent? options)
    {
        options = null;
        var fresh = false;
        if (_options.TryGetValue(characterName, out var cached))
        {
            options = cached.Options;
            fresh = _timing.RealTime - cached.Received < CacheTime;
        }

        if (!fresh && _requested.Add(characterName))
            RaiseNetworkEvent(new RequestFactionRankOptionsEvent(characterName));

        return options != null;
    }

    public void SetRank(string characterName, string job, string pin)
    {
        RaiseNetworkEvent(new SetFactionRankEvent(characterName, job, pin));
    }

    // Rank dropdown for one job, used by the lobby editor and the latejoin list. Null when the job has
    // no pins, or when the options haven't come back from the server yet (pending is true then, so the
    // caller knows to redraw once they land).
    public OptionButton? BuildPicker(string? characterName, JobPrototype job, float minWidth, out bool pending)
    {
        pending = false;
        if (string.IsNullOrWhiteSpace(characterName) || job.Rank is not { Pins.Count: > 0 })
            return null;

        if (!TryGetOptions(characterName, out var options))
        {
            pending = true;
            return null;
        }

        var jobOptions = options.Jobs.FirstOrDefault(j => j.Job == job.ID);
        if (jobOptions?.Held is not { } held)
            return null;

        var picker = new OptionButton
        {
            MinWidth = minWidth,
            VerticalAlignment = Control.VAlignment.Center,
            Margin = new Thickness(3f, 0f, 3f, 0f),
            ToolTip = Loc.GetString("faction-rank-picker-tooltip"),
        };

        for (var i = 0; i < jobOptions.Ranks.Count; i++)
        {
            var option = jobOptions.Ranks[i];
            var label = option.Unlocked
                ? option.Name
                : option.Capped
                    ? Loc.GetString("faction-rank-picker-capped", ("rank", option.Name))
                    : Loc.GetString("faction-rank-picker-locked", ("rank", option.Name), ("hours", option.Hours));

            picker.AddItem(label, i);
            picker.SetItemDisabled(i, !option.Unlocked);

            if (option.Pin == held)
                picker.SelectId(i);
        }

        picker.OnItemSelected += args =>
        {
            picker.SelectId(args.Id);
            SetRank(characterName, job.ID, jobOptions.Ranks[args.Id].Pin);
        };

        return picker;
    }

    // #Cythisiax Added - Tier rank picker. One rank dropdown for a whole tier (NCRA Officer, NCO, Enlisted)
    // holding every rank its jobs can wear, lowest first. Picking one sets that rank on every job in the
    // tier that has it unlocked, so whichever role you end up in you wear what you picked. Roles that
    // can't wear it get greyed out with the reason. Nobody moves up on their own, it's still the
    // player's pick, the same rank list and the same server checks as the per job dropdown.
    // A role whose lowest rank sits above the pick, like the Commander starting at Captain, isn't shut,
    // it just wears its own lowest rank, so nobody ends up under where the role starts.

    // the tier pick this session, so it sticks while the server answers each job one by one
    private readonly Dictionary<(string Character, string Tier), string> _tierPicks = new();

    public OptionButton? BuildTierPicker(
        string? characterName,
        string tierId,
        IReadOnlyList<JobPrototype> jobs,
        float minWidth,
        out bool pending,
        out (string Pin, string Name)? picked,
        Action<string, string> onPicked)
    {
        pending = false;
        picked = null;
        if (string.IsNullOrWhiteSpace(characterName) || !jobs.Any(j => j.Rank is { Pins.Count: > 0 }))
            return null;

        if (!TryGetOptions(characterName, out var options))
        {
            pending = true;
            return null;
        }

        var jobOptions = new List<FactionRankJobOptions>();
        foreach (var job in jobs)
        {
            if (options.Jobs.FirstOrDefault(j => j.Job == job.ID) is { } found)
                jobOptions.Add(found);
        }

        // every rank in the tier once, unlocked if any job has it unlocked, the lowest hours if none do
        var choices = new List<TierRankChoice>();
        foreach (var jobOption in jobOptions)
        {
            foreach (var option in jobOption.Ranks)
            {
                var existing = choices.FirstOrDefault(c => c.Pin == option.Pin);
                if (existing == null)
                {
                    choices.Add(new TierRankChoice(option.Pin, option.Name, option.Unlocked, option.Capped, option.Hours));
                    continue;
                }

                existing.Unlocked |= option.Unlocked;
                existing.Capped |= option.Capped;
                existing.Hours = Math.Min(existing.Hours, option.Hours);
            }
        }

        if (choices.Count == 0)
            return null;

        choices = choices.OrderBy(c => RankOrder(c.Pin)).ToList();

        // what shows as picked, this session's pick first, then a rank every able job already wears
        string? pickedPin = null;
        if (_tierPicks.TryGetValue((characterName, tierId), out var remembered)
            && choices.Any(c => c.Pin == remembered && c.Unlocked))
        {
            pickedPin = remembered;
        }
        else
        {
            for (var i = choices.Count - 1; i >= 0; i--)
            {
                var choice = choices[i];
                if (!choice.Unlocked || !jobOptions.Any(j => j.Held == choice.Pin))
                    continue;

                var everyoneWearsIt = jobOptions.All(j =>
                    j.Held == choice.Pin || !j.Ranks.Any(r => r.Pin == choice.Pin && r.Unlocked));
                if (everyoneWearsIt)
                {
                    pickedPin = choice.Pin;
                    break;
                }
            }
        }

        var picker = new OptionButton
        {
            MinWidth = minWidth,
            VerticalAlignment = Control.VAlignment.Center,
            ToolTip = Loc.GetString("job-tier-rank-tooltip"),
        };

        // the first line just says pick a rank, it shows until one is picked
        picker.AddItem(Loc.GetString("job-tier-rank-none"), 0);
        picker.SetItemDisabled(0, true);
        picker.SelectId(0);

        for (var i = 0; i < choices.Count; i++)
        {
            var choice = choices[i];
            var label = choice.Unlocked
                ? choice.Name
                : choice.Capped
                    ? Loc.GetString("faction-rank-picker-capped", ("rank", choice.Name))
                    : Loc.GetString("faction-rank-picker-locked", ("rank", choice.Name), ("hours", choice.Hours));

            picker.AddItem(label, i + 1);
            picker.SetItemDisabled(i + 1, !choice.Unlocked);

            if (choice.Pin == pickedPin)
            {
                picker.SelectId(i + 1);
                picked = (choice.Pin, choice.Name);
            }
        }

        var name = characterName;
        picker.OnItemSelected += args =>
        {
            if (args.Id <= 0)
                return;

            picker.SelectId(args.Id);
            var choice = choices[args.Id - 1];
            _tierPicks[(name, tierId)] = choice.Pin;

            foreach (var jobOption in jobOptions)
            {
                if (jobOption.Ranks.Any(r => r.Pin == choice.Pin && r.Unlocked))
                    SetRank(name, jobOption.Job, choice.Pin);
                else if (FloorRank(jobOption, choice.Pin) is { } floor) // #Cythisiax Added - below the role's lowest rank, wear its lowest
                    SetRank(name, jobOption.Job, floor.Pin);
            }

            onPicked(choice.Pin, choice.Name);
        };

        return picker;
    }

    // Why a role can't wear the tier's picked rank, or null when it can. Roles with no rank list keep
    // their own set rank, so they're always fine.
    public string? RoleBlockReason(string? characterName, JobPrototype job, string pin, string rankName)
    {
        if (string.IsNullOrWhiteSpace(characterName)
            || job.Rank is not { Pins.Count: > 0 }
            || !_options.TryGetValue(characterName, out var cached)
            || cached.Options.Jobs.FirstOrDefault(j => j.Job == job.ID) is not { } jobOption)
            return null;

        var option = jobOption.Ranks.FirstOrDefault(r => r.Pin == pin);
        if (option == null && FloorRank(jobOption, pin) != null) // #Cythisiax Added - wears its lowest rank instead
            return null;
        if (option == null)
            return Loc.GetString("job-tier-role-no-rank", ("rank", rankName));
        if (option.Unlocked)
            return null;
        if (option.Capped)
            return Loc.GetString("job-tier-role-rank-capped", ("rank", rankName));
        return Loc.GetString("job-tier-role-rank-hours", ("rank", rankName), ("hours", option.Hours));
    }

    // #Cythisiax Added - The rank a role wears when the tier's pick is under its lowest one, so the note
    // under it can say so. Null when the role has the picked rank or it's above the role.
    public string? RoleFloorRankName(string? characterName, JobPrototype job, string pin)
    {
        if (string.IsNullOrWhiteSpace(characterName)
            || job.Rank is not { Pins.Count: > 0 }
            || !_options.TryGetValue(characterName, out var cached)
            || cached.Options.Jobs.FirstOrDefault(j => j.Job == job.ID) is not { } jobOption
            || jobOption.Ranks.Any(r => r.Pin == pin))
            return null;

        return FloorRank(jobOption, pin)?.Name;
    }

    // the role's lowest rank when the pin sits under it
    private FactionRankOption? FloorRank(FactionRankJobOptions jobOption, string pin)
    {
        if (jobOption.Ranks.Count == 0)
            return null;

        var lowest = jobOption.Ranks[0];
        return RankOrder(pin) < RankOrder(lowest.Pin) ? lowest : null;
    }

    // Enlisted, then warrant officers, then officers, going by the paygrade on the pin. Pins without
    // one keep the order they came in.
    private int RankOrder(string pin)
    {
        if (!_prototypes.TryIndex<EntityPrototype>(pin, out var proto)
            || !proto.TryComp<FactionRankComponent>(out var rank, _componentFactory)
            || rank.Paygrade is not { Length: >= 3 } paygrade
            || !int.TryParse(paygrade.AsSpan(2), out var number))
            return int.MaxValue;

        var group = char.ToUpperInvariant(paygrade[0]) switch
        {
            'E' => 0,
            'W' => 1,
            'O' => 2,
            _ => 3,
        };
        return group * 100 + number;
    }

    private sealed class TierRankChoice(string pin, string name, bool unlocked, bool capped, int hours)
    {
        public readonly string Pin = pin;
        public readonly string Name = name;
        public bool Unlocked = unlocked;
        public bool Capped = capped;
        public int Hours = hours;
    }
}
