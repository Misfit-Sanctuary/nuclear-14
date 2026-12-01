// #Cythisiax Added - Job tier row for the lobby and latejoin lists. A slim row with the tier name on the
// left and a short note on the right, open slots in latejoin or what you picked in the lobby. While it's
// closed a line under it says what's inside, so nobody has to open it to see which jobs are free. Click
// it and the jobs open right there in the list. Which tiers are open is remembered for both lists.
// Open it and a rank dropdown sits on top, every rank the tier's jobs can wear. Pick a rank, then pick
// a role under it. Roles that can't wear that rank go grey with the reason under them. Roles that
// start above the pick stay open and say which rank they'll wear instead.
// Tiers where every job is its own rank, like the Brotherhood castes, don't have pins. There the
// dropdown lists the jobs themselves, lowest first, locked ones show the faction hours they need,
// and only the picked one shows under it. Switching rank moves your priority over to the new job.
// A row can also hold a few ladders next to roles that always show, like the Legion's Decanus line
// beside the Vexillarius. Jobs on one ladder share a rank line, each line gets its own dropdown right
// where it sits in the row, and the roles without a line show like normal.
// Tiers with the rank pick off are just a folder, no dropdown on top and each job keeps its own.
// The row and the faction header above it show an icon, the tier's own or its top job's, so a faction
// reads at a glance.
// It only changes how the list looks, the jobs inside work the same as always.

using System.Linq;
using System.Numerics;
using Content.Client._Misfits.FactionRank;
using Content.Shared._Misfits.JobTier;
using Content.Shared.Customization.Systems;
using Content.Shared.Preferences;
using Content.Shared.Roles;
using Content.Shared.StatusIcon;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Client.Utility;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Client._Misfits.JobTier;

public sealed class JobTierGroup : BoxContainer
{
    private static readonly HashSet<string> Expanded = new();

    public readonly JobTierPrototype Tier;
    public readonly BoxContainer Jobs;
    public readonly List<JobPrototype> TierJobs = new();
    public readonly HashSet<string> LockedJobs = new();

    private readonly Label _arrow;
    private readonly TextureRect _icon;
    private readonly Label _detail;
    private readonly RichTextLabel _summary;
    private readonly BoxContainer _rankRow;
    private readonly List<(JobPrototype Job, Control Holder, Control Row, Label Reason, Action<string?>? OnBlocked)> _roles = new();

    // the job picked as rank in a tier without pins, per character, kept while the game is open
    private static readonly Dictionary<(string Character, string Tier), string> JobRankPicks = new();

    // tiers without pins, the lobby hands this in so the priority follows the picked job along its ladder
    public Action<IReadOnlyList<JobPrototype>, JobPrototype>? OnRankJobPicked;

    // the dropdown rows for ladders that sit inside the role list, cleared on every redraw
    private readonly List<Control> _lineRows = new();
    private bool _hasSummary;
    private string? _detailText;
    private string? _rankName;

    public JobTierGroup(JobTierPrototype tier)
    {
        Tier = tier;
        Orientation = LayoutOrientation.Vertical;
        Margin = new Thickness(0f, 2f, 0f, 2f);

        _arrow = new Label { MinWidth = 14f };
        _icon = IconRect();
        _icon.Visible = false;
        _detail = new Label
        {
            HorizontalExpand = true,
            Align = Label.AlignMode.Right,
            ClipText = true,
            StyleClasses = { "LabelSubText" },
        };

        var header = new ContainerButton
        {
            HorizontalExpand = true,
            ToolTip = Loc.GetString("job-tier-tooltip"),
            StyleClasses = { ContainerButton.StyleClassButton },
            Children =
            {
                new BoxContainer
                {
                    Orientation = LayoutOrientation.Horizontal,
                    SeparationOverride = 6,
                    Margin = new Thickness(6f, 1f, 8f, 1f),
                    Children =
                    {
                        _arrow,
                        _icon,
                        new Label { Text = tier.LocalizedName },
                        _detail,
                    },
                },
            },
        };

        _summary = new RichTextLabel
        {
            StyleClasses = { "LabelSubText" },
            Margin = new Thickness(22f, 0f, 3f, 2f),
        };

        _rankRow = new BoxContainer
        {
            Orientation = LayoutOrientation.Horizontal,
            SeparationOverride = 8,
            Margin = new Thickness(14f, 2f, 0f, 4f),
        };

        Jobs = new BoxContainer
        {
            Orientation = LayoutOrientation.Vertical,
            Margin = new Thickness(14f, 0f, 0f, 4f),
        };

        header.OnPressed += _ =>
        {
            if (!Expanded.Add(tier.ID))
                Expanded.Remove(tier.ID);
            UpdateOpen();
        };

        AddChild(header);
        AddChild(_summary);
        AddChild(_rankRow);
        AddChild(Jobs);
        UpdateOpen();
    }

    private void UpdateOpen()
    {
        var open = Expanded.Contains(Tier.ID);
        _arrow.Text = open ? "–" : "+";
        Jobs.Visible = open;
        _rankRow.Visible = open && _rankRow.ChildCount > 0;
        _summary.Visible = !open && _hasSummary;
    }

    public void SetHeader(string? detail)
    {
        _detailText = detail;
        UpdateHeader();
    }

    // the picked rank leads the note on the right, then the open slots or picked priorities
    private void UpdateHeader()
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(_rankName))
            parts.Add(_rankName);
        if (!string.IsNullOrEmpty(_detailText))
            parts.Add(_detailText);
        _detail.Text = string.Join("  ·  ", parts);
    }

    // Puts a role row in the tier with a spot for the reason under it. The lobby only greys the row,
    // latejoin also hands in what to do with the join button.
    public void AddRole(JobPrototype job, Control row, Action<string?>? onBlocked = null)
    {
        var reason = new Label
        {
            Visible = false,
            StyleClasses = { "LabelSubText" },
            Margin = new Thickness(24f, 0f, 0f, 2f),
        };

        var holder = new BoxContainer
        {
            Orientation = LayoutOrientation.Vertical,
            Children = { row, reason },
        };
        Jobs.AddChild(holder);
        _roles.Add((job, holder, row, reason, onBlocked));
    }

    // Builds the tier's rank dropdown and greys the roles that can't wear what's picked. Pending is
    // true while the server hasn't sent the ranks yet, so the caller knows to redraw later.
    public void SetupRank(FactionRankPreferenceSystem ranks, string? characterName, out bool pending,
        IReadOnlyDictionary<string, JobPriority>? priorities = null)
    {
        _rankRow.RemoveAllChildren();
        foreach (var lineRow in _lineRows)
            lineRow.Orphan();
        _lineRows.Clear();

        if (!Tier.RankPick)
        {
            pending = false;
            UpdateOpen();
            return;
        }

        if (!TierJobs.Any(j => j.Rank is { Pins.Count: > 0 }))
        {
            pending = false;
            SetupJobRanks(characterName, priorities);
            UpdateOpen();
            return;
        }

        var picker = ranks.BuildTierPicker(characterName, Tier.ID, TierJobs, 205, out pending, out var picked,
            (pin, name) => ShowRank(ranks, characterName, pin, name));

        if (picker != null)
        {
            _rankRow.AddChild(new Label
            {
                Text = Loc.GetString("job-tier-rank-label"),
                VerticalAlignment = VAlignment.Center,
            });
            _rankRow.AddChild(picker);
            _rankRow.AddChild(new Label
            {
                Text = Loc.GetString("job-tier-rank-hint"),
                VerticalAlignment = VAlignment.Center,
                HorizontalExpand = true,
                ClipText = true,
                StyleClasses = { "LabelSubText" },
            });
        }

        if (picked is { } rank)
            ShowRank(ranks, characterName, rank.Pin, rank.Name);
        else
            ShowRank(ranks, characterName, null, null);

        UpdateOpen();
    }

    private void ShowRank(FactionRankPreferenceSystem ranks, string? characterName, string? pin, string? rankName)
    {
        _rankName = rankName;
        UpdateHeader();

        foreach (var (job, _, row, reasonLabel, onBlocked) in _roles)
        {
            var reason = pin == null || rankName == null
                ? null
                : ranks.RoleBlockReason(characterName, job, pin, rankName);

            // #Cythisiax Added - roles starting above the pick say what they'll wear instead
            var floor = reason == null && pin != null ? ranks.RoleFloorRankName(characterName, job, pin) : null;
            var note = reason ?? (floor == null ? null : Loc.GetString("job-tier-role-rank-floor", ("rank", floor)));

            row.Modulate = reason == null ? Color.White : new Color(1f, 1f, 1f, 0.45f);
            reasonLabel.Text = note ?? string.Empty;
            reasonLabel.Visible = note != null;
            onBlocked?.Invoke(reason);
        }
    }

    // the rank dropdowns for tiers where each job is its own rank. A row whose jobs name no rank line is
    // one ladder with the dropdown on top, otherwise each line gets a dropdown where it sits in the row
    private void SetupJobRanks(string? characterName, IReadOnlyDictionary<string, JobPriority>? priorities)
    {
        if (!TierJobs.Any(j => j.RankLine != null))
        {
            SetupJobRank(characterName, priorities, TierJobs, string.Empty, null);
            return;
        }

        _rankName = null;
        UpdateHeader();
        foreach (var line in TierJobs.Where(j => j.RankLine != null).GroupBy(j => j.RankLine!))
        {
            var lineRow = new BoxContainer
            {
                Orientation = LayoutOrientation.Horizontal,
                SeparationOverride = 8,
                Margin = new Thickness(0f, 2f, 0f, 2f),
            };
            SetupJobRank(characterName, priorities, line.ToList(), line.Key, lineRow);
        }
    }

    private void SetupJobRank(string? characterName, IReadOnlyDictionary<string, JobPriority>? priorities,
        IReadOnlyList<JobPrototype> lineJobs, string line, BoxContainer? lineRow)
    {
        var whole = lineRow == null;
        var choices = lineJobs.OrderBy(j => j.RealDisplayWeight).ToList();
        if (choices.Count < 2)
        {
            ShowJobRank(choices, null, whole);
            return;
        }

        var key = (characterName ?? string.Empty, Tier.ID + "/" + line);

        // the pick from this session, then the job you already put a priority on, then the highest unlocked one
        JobPrototype? picked = null;
        if (JobRankPicks.TryGetValue(key, out var remembered))
            picked = choices.FirstOrDefault(j => j.ID == remembered);

        if (picked == null && priorities != null)
        {
            picked = choices
                .Where(j => priorities.TryGetValue(j.ID, out var p) && p != JobPriority.Never)
                .OrderByDescending(j => priorities[j.ID])
                .ThenByDescending(j => j.RealDisplayWeight)
                .FirstOrDefault();
        }

        picked ??= choices.LastOrDefault(j => !LockedJobs.Contains(j.ID));

        var picker = new OptionButton
        {
            MinWidth = 205,
            VerticalAlignment = VAlignment.Center,
            ToolTip = Loc.GetString("job-tier-rank-tooltip"),
        };

        picker.AddItem(Loc.GetString("job-tier-rank-none"), 0);
        picker.SetItemDisabled(0, true);
        picker.SelectId(0);

        for (var i = 0; i < choices.Count; i++)
        {
            var job = choices[i];
            var name = RankName(job);
            var locked = LockedJobs.Contains(job.ID);
            var hours = FactionHours(job);
            var label = !locked
                ? name
                : hours > 0
                    ? Loc.GetString("faction-rank-picker-locked", ("rank", name), ("hours", hours))
                    : Loc.GetString("job-tier-rank-locked", ("rank", name));

            picker.AddItem(label, i + 1);
            picker.SetItemDisabled(i + 1, locked && job != picked);
            if (job == picked)
                picker.SelectId(i + 1);
        }

        picker.OnItemSelected += args =>
        {
            if (args.Id <= 0)
                return;

            picker.SelectId(args.Id);
            var job = choices[args.Id - 1];
            JobRankPicks[key] = job.ID;
            ShowJobRank(choices, job, whole);
            OnRankJobPicked?.Invoke(choices, job);
        };

        var row = lineRow ?? _rankRow;
        row.AddChild(new Label
        {
            Text = Loc.GetString("job-tier-rank-label"),
            VerticalAlignment = VAlignment.Center,
        });
        row.AddChild(picker);

        if (lineRow != null)
            PlaceLine(lineRow, choices);

        ShowJobRank(choices, picked, whole);
    }

    // puts a ladder's dropdown where its top job sat in the row, with the ladder's jobs right under it
    private void PlaceLine(BoxContainer lineRow, IReadOnlyList<JobPrototype> lineJobs)
    {
        var holders = _roles.Where(r => lineJobs.Contains(r.Job)).Select(r => r.Holder).ToList();
        if (holders.Count == 0)
            return;

        var index = holders.Min(h => h.GetPositionInParent());
        Jobs.AddChild(lineRow);
        lineRow.SetPositionInParent(index);
        for (var i = 0; i < holders.Count; i++)
            holders[i].SetPositionInParent(index + 1 + i);

        _lineRows.Add(lineRow);
    }

    // only the picked job of the ladder shows, the others on it are other ranks
    private void ShowJobRank(IReadOnlyList<JobPrototype> lineJobs, JobPrototype? picked, bool whole)
    {
        var rankName = picked == null ? null : RankName(picked);
        if (whole)
        {
            _rankName = rankName;
            UpdateHeader();
        }

        foreach (var (job, holder, row, reasonLabel, onBlocked) in _roles)
        {
            if (!lineJobs.Contains(job))
                continue;

            var shown = picked == null || job == picked;
            holder.Visible = shown;
            row.Modulate = Color.White;
            reasonLabel.Visible = false;
            onBlocked?.Invoke(shown ? null : Loc.GetString("job-tier-role-no-rank", ("rank", rankName ?? string.Empty)));
        }
    }

    private static string RankName(JobPrototype job)
    {
        return string.IsNullOrWhiteSpace(job.Rank?.Name) ? job.LocalizedName : job.Rank.Name;
    }

    // the faction hours a job asks for, the number players know the ranks by
    private static int FactionHours(JobPrototype job)
    {
        var hours = 0d;
        foreach (var requirement in job.Requirements ?? new())
        {
            if (requirement is CharacterDepartmentTimeRequirement { Inverted: false } department)
                hours = Math.Max(hours, department.Min.TotalHours);
        }

        return (int) Math.Ceiling(hours);
    }

    public void SetSummary(IReadOnlyCollection<string> parts)
    {
        _hasSummary = parts.Count > 0;
        _summary.SetMessage(FormattedMessage.FromMarkupPermissive(string.Join("  ·  ", parts)));
        UpdateOpen();
    }

    // Job name without the faction word every job in the tier starts with, so NCR Medic reads as Medic
    public string ShortName(JobPrototype job)
    {
        var name = job.LocalizedName;
        var space = TierJobs.Count > 1 ? TierJobs[0].LocalizedName.IndexOf(' ') : -1;
        if (space <= 0)
            return name;

        var prefix = TierJobs[0].LocalizedName.Substring(0, space + 1);
        foreach (var other in TierJobs)
        {
            if (!other.LocalizedName.StartsWith(prefix, StringComparison.Ordinal))
                return name;
        }

        return name.Length > prefix.Length ? name.Substring(prefix.Length) : name;
    }

    // Finds the tier row a job goes in, making it the first time it comes up so the tier sits where its
    // top job would have been. Null for jobs without a tier, those go straight in the list.
    public static JobTierGroup? GroupFor(
        JobPrototype job,
        BoxContainer list,
        Dictionary<string, JobTierGroup> groups,
        IPrototypeManager prototypes)
    {
        if (job.Tier is not { } tierId || !prototypes.TryIndex(tierId, out var tier))
            return null;

        if (!groups.TryGetValue(tier.ID, out var group))
        {
            group = new JobTierGroup(tier);
            groups[tier.ID] = group;
            list.AddChild(group);
        }

        group.TierJobs.Add(job);
        if (group.TierJobs.Count == 1)
            group.SetIcon(IconTexture(prototypes, tier.Icon ?? job.Icon));
        return group;
    }

    private void SetIcon(Texture? texture)
    {
        _icon.Texture = texture;
        _icon.Visible = texture != null;
    }

    private static TextureRect IconRect()
    {
        return new TextureRect
        {
            Stretch = TextureRect.StretchMode.KeepAspectCentered,
            SetSize = new Vector2(16f, 16f),
            VerticalAlignment = VAlignment.Center,
        };
    }

    private static Texture? IconTexture(IPrototypeManager prototypes, ProtoId<JobIconPrototype> icon)
    {
        return prototypes.TryIndex(icon, out var proto) ? proto.Icon.Frame0() : null;
    }

    // puts the faction's icon in front of a department header's name, its top job's icon
    public static void AddHeaderIcon(Button button, IPrototypeManager prototypes, JobPrototype? topJob)
    {
        if (topJob == null || IconTexture(prototypes, topJob.Icon) is not { } texture)
            return;

        var label = button.Label;
        button.RemoveChild(label);

        var icon = IconRect();
        icon.Texture = texture;
        button.AddChild(new BoxContainer
        {
            Orientation = LayoutOrientation.Horizontal,
            HorizontalAlignment = HAlignment.Center,
            SeparationOverride = 6,
            Children = { icon, label },
        });
    }

    public static string Grey(string text)
    {
        return $"[color=#8a8a8a]{FormattedMessage.EscapeText(text)}[/color]";
    }

    public static string Plain(string text)
    {
        return FormattedMessage.EscapeText(text);
    }
}
