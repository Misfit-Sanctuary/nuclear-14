// #Cythisiax Added - Custom loadout kit on the client. Opens the kit builder for a role from the lobby
// or latejoin list with the character's look for the preview, asks the server what's saved and sends
// the player's kit back when they hit save. The character setup Loadout tab listens here too, it asks
// for each role's kit as it's shown and saves them when the character is saved.
// Saving from the kit window also tells the loadout reminder the role has been set up.

using Content.Shared._Misfits.LoadoutKit;
using Content.Shared.Preferences;
using Content.Shared.Roles;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Prototypes;

namespace Content.Client._Misfits.LoadoutKit;

public sealed class LoadoutKitPreferenceSystem : EntitySystem
{
    [Dependency] private readonly IPrototypeManager _prototypes = default!;

    private LoadoutKitWindow? _window;

    public event Action<LoadoutKitStateEvent>? StateReceived;

    // the kit window saved a role, with the character name and job
    public event Action<string?, string>? WindowSaved;

    public override void Initialize()
    {
        SubscribeNetworkEvent<LoadoutKitStateEvent>(OnState);
    }

    public override void Shutdown()
    {
        _window?.Close();
        _window = null;
    }

    private void OnState(LoadoutKitStateEvent ev)
    {
        StateReceived?.Invoke(ev);

        if (_window is { Disposed: false } window
            && window.CharacterName == ev.CharacterName
            && window.Job.ID == ev.Job)
            window.SetPicks(ev.Picks, ev.Saved, ev.Pin);
    }

    public bool HasKit(JobPrototype job)
    {
        return LoadoutKitPrototype.ForJob(_prototypes, job.ID) != null;
    }

    // Small Kit button for a role row, null when the role has no kit list
    public Button? BuildButton(Func<HumanoidCharacterProfile?> profile, JobPrototype job)
    {
        if (!HasKit(job))
            return null;

        var button = new Button
        {
            Text = Loc.GetString("loadout-kit-button"),
            ToolTip = Loc.GetString("loadout-kit-button-tooltip"),
            VerticalAlignment = Control.VAlignment.Center,
            Margin = new Thickness(3f, 0f, 3f, 0f),
        };
        button.OnPressed += _ => Open(profile(), job);
        return button;
    }

    public void Open(HumanoidCharacterProfile? profile, JobPrototype job)
    {
        if (LoadoutKitPrototype.ForJob(_prototypes, job.ID) is not { } kit)
            return;

        var characterName = profile?.Name;
        _window?.Close();
        _window = new LoadoutKitWindow(kit, job, profile);
        _window.OnSave += picks =>
        {
            Save(characterName, job.ID, picks);
            WindowSaved?.Invoke(characterName, job.ID);
        };
        _window.OnClose += () => _window = null;
        _window.OpenCentered();

        Request(characterName, job.ID);
    }

    public void Request(string? characterName, string job)
    {
        if (!string.IsNullOrWhiteSpace(characterName))
            RaiseNetworkEvent(new RequestLoadoutKitEvent(characterName, job));
    }

    public void Save(string? characterName, string job, List<LoadoutKitPick> picks)
    {
        if (!string.IsNullOrWhiteSpace(characterName))
            RaiseNetworkEvent(new SaveLoadoutKitEvent(characterName, job, picks));
    }
}
