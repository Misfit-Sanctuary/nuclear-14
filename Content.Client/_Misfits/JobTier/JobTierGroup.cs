// #Cythisiax Added - Job tier row for the lobby and latejoin lists. A slim row with the tier name on the
// left and a short note on the right, open slots in latejoin or what you picked in the lobby. While it's
// closed a line under it says what's inside, so nobody has to open it to see which jobs are free. Click
// it and the jobs open right there in the list. Which tiers are open is remembered for both lists.
// Open it and a rank dropdown sits on top, every rank the tier's jobs can wear. Pick a rank, then pick
// a role under it. Roles that can't wear that rank go grey with the reason under them.
// It only changes how the list looks, the jobs inside work the same as always.

using Content.Client._Misfits.FactionRank;
using Content.Shared._Misfits.JobTier;
using Content.Shared.Roles;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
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
    private readonly Label _detail;
    private readonly RichTextLabel _summary;
    private readonly BoxContainer _rankRow;
    private readonly List<(JobPrototype Job, Control Row, Label Reason, Action<string?>? OnBlocked)> _roles = new();
    private bool _hasSummary;
    private string? _detailText;
    private string? _rankName;

    public JobTierGroup(JobTierPrototype tier)
    {
        Tier = tier;
        Orientation = LayoutOrientation.Vertical;
        Margin = new Thickness(0f, 2f, 0f, 2f);

        _arrow = new Label { MinWidth = 14f };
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

        Jobs.AddChild(new BoxContainer
        {
            Orientation = LayoutOrientation.Vertical,
            Children = { row, reason },
        });
        _roles.Add((job, row, reason, onBlocked));
    }

    // Builds the tier's rank dropdown and greys the roles that can't wear what's picked. Pending is
    // true while the server hasn't sent the ranks yet, so the caller knows to redraw later.
    public void SetupRank(FactionRankPreferenceSystem ranks, string? characterName, out bool pending)
    {
        _rankRow.RemoveAllChildren();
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

        foreach (var (job, row, reasonLabel, onBlocked) in _roles)
        {
            var reason = pin == null || rankName == null
                ? null
                : ranks.RoleBlockReason(characterName, job, pin, rankName);

            row.Modulate = reason == null ? Color.White : new Color(1f, 1f, 1f, 0.45f);
            reasonLabel.Text = reason ?? string.Empty;
            reasonLabel.Visible = reason != null;
            onBlocked?.Invoke(reason);
        }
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
        return group;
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
