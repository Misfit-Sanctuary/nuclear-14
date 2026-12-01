// #Cythisiax Added - Reminder for people who never opened the new loadout sheet. When you ready up or
// pick a role in latejoin and one of your roles has faction gear you never set up, a small window pops
// up saying so. Customize opens character setup on the Loadout tab for that role. Default goes ahead with
// the round start gear and remembers it on the character, so it won't ask about that role again.
// Saving a role from the Loadout tab or the kit window counts as setting it up too.

using System.Linq;
using System.Numerics;
using Content.Client.Lobby;
using Robust.Client.UserInterface;
using Content.Shared._Misfits.LoadoutKit;
using Content.Shared.Preferences;
using Content.Shared.Roles;
using Robust.Client.UserInterface.Controls;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared.Prototypes;

namespace Content.Client._Misfits.LoadoutKit;

public sealed class LoadoutReminderSystem : EntitySystem
{
    [Dependency] private readonly IClientPreferencesManager _preferences = default!;
    [Dependency] private readonly IPrototypeManager _prototypes = default!;
    [Dependency] private readonly LoadoutKitPreferenceSystem _kits = default!;
    [Dependency] private readonly IUserInterfaceManager _ui = default!;

    private DefaultWindow? _window;

    public override void Initialize()
    {
        _kits.WindowSaved += OnWindowSaved;
    }

    public override void Shutdown()
    {
        _kits.WindowSaved -= OnWindowSaved;
        _window?.Close();
        _window = null;
    }

    // saving from the latejoin kit window counts as setting the role up
    private void OnWindowSaved(string? characterName, string job)
    {
        if (SelectedProfile() is { } profile && profile.Name == characterName)
            Remember(new[] { job });
    }

    // Roles out of these that have faction gear the selected character never set up
    public List<JobPrototype> Untouched(IEnumerable<string> jobs)
    {
        var result = new List<JobPrototype>();
        if (SelectedProfile() is not { } profile)
            return result;

        foreach (var id in jobs.Distinct())
        {
            if (_prototypes.TryIndex<JobPrototype>(id, out var job)
                && _kits.HasKit(job)
                && !profile.HasRoleLoadout(id))
                result.Add(job);
        }

        return result;
    }

    // The roles the character has turned on in the Jobs tab, the ones a ready up could land on. Highest
    // priority first, so Customize opens the role they're most likely to get.
    public IEnumerable<string> ReadyJobs()
    {
        if (SelectedProfile() is not { } profile)
            return Enumerable.Empty<string>();

        return profile.JobPriorities
            .Where(p => p.Value != JobPriority.Never)
            .OrderByDescending(p => p.Value)
            .Select(p => p.Key);
    }

    // Goes ahead right away when every role is set up, otherwise asks first. Default goes ahead after
    // remembering the roles, Customize opens the Loadout tab on the first role and doesn't go ahead.
    public void Check(IEnumerable<string> jobs, Action go, Action? cancelled = null)
    {
        var untouched = Untouched(jobs);
        if (untouched.Count == 0)
        {
            go();
            return;
        }

        _window?.Close();

        var window = new DefaultWindow
        {
            Title = Loc.GetString("loadout-reminder-title"),
            MinSize = new Vector2(380, 130),
            Resizable = false,
        };
        _window = window;

        var customize = new Button { Text = Loc.GetString("loadout-reminder-customize"), HorizontalExpand = true };
        var useDefault = new Button { Text = Loc.GetString("loadout-reminder-default"), HorizontalExpand = true };

        var decided = false;
        customize.OnPressed += _ =>
        {
            decided = true;
            window.Close();
            cancelled?.Invoke();
            _ui.GetUIController<LobbyUIController>().OpenLoadoutFor(untouched[0].ID);
        };
        useDefault.OnPressed += _ =>
        {
            decided = true;
            window.Close();
            Remember(untouched.Select(j => j.ID));
            go();
        };
        window.OnClose += () =>
        {
            if (!decided)
                cancelled?.Invoke();
            if (_window == window)
                _window = null;
        };

        window.Contents.AddChild(new BoxContainer
        {
            Orientation = BoxContainer.LayoutOrientation.Vertical,
            SeparationOverride = 8,
            Children =
            {
                new Label { Text = Loc.GetString("loadout-reminder-text") },
                new BoxContainer
                {
                    Orientation = BoxContainer.LayoutOrientation.Horizontal,
                    SeparationOverride = 8,
                    Children = { customize, useDefault },
                },
            },
        });

        window.OpenCentered();
    }

    // Gives each role its own loadout set on the character, kept the same as what it already wears,
    // which is the marker that says the role was looked at
    private void Remember(IEnumerable<string> jobs)
    {
        if (_preferences.Preferences is not { } prefs
            || prefs.SelectedCharacter is not HumanoidCharacterProfile profile)
            return;

        var changed = profile;
        foreach (var job in jobs)
        {
            if (!changed.HasRoleLoadout(job))
                changed = changed.WithRoleLoadout(job, changed.RoleLoadouts(job, _prototypes), _prototypes);
        }

        if (!ReferenceEquals(changed, profile))
            _preferences.UpdateCharacter(changed, prefs.SelectedCharacterIndex);
    }

    private HumanoidCharacterProfile? SelectedProfile()
    {
        return _preferences.Preferences?.SelectedCharacter as HumanoidCharacterProfile;
    }
}
