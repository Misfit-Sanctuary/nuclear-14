// #Cythisiax Added - Kit window for the latejoin list. It's the same loadout sheet as the character
// setup Loadout tab, just with the faction gear only, since normal loadout picks are set in character
// setup and saved with the character. Save sends the kit to the server.

using System.Numerics;
using Content.Shared._Misfits.LoadoutKit;
using Content.Shared.Preferences;
using Content.Shared.Roles;
using Robust.Client.UserInterface.Controls;
using Robust.Client.UserInterface.CustomControls;

namespace Content.Client._Misfits.LoadoutKit;

public sealed class LoadoutKitWindow : DefaultWindow
{
    public readonly string? CharacterName;
    public readonly JobPrototype Job;

    public event Action<List<LoadoutKitPick>>? OnSave;

    private readonly LoadoutSheet _sheet;
    private readonly Label _status;
    private readonly Button _save;

    public LoadoutKitWindow(LoadoutKitPrototype kit, JobPrototype job, HumanoidCharacterProfile? profile)
    {
        CharacterName = profile?.Name;
        Job = job;

        Title = Loc.GetString("loadout-kit-window-title", ("job", job.LocalizedName));
        MinSize = SetSize = new Vector2(1060, 700);

        _status = new Label
        {
            HorizontalExpand = true,
            ClipText = true,
            StyleClasses = { "LabelSubText" },
            Text = Loc.GetString(profile == null ? "loadout-kit-no-character" : "loadout-kit-loading"),
        };

        _sheet = new LoadoutSheet(job, profile, kit, kit, false, 0);
        _sheet.KitChanged += () => _status.Text = Loc.GetString("loadout-kit-unsaved");

        var clear = new Button { Text = Loc.GetString("loadout-kit-clear") };
        clear.OnPressed += _ => _sheet.ClearAll();

        _save = new Button { Text = Loc.GetString("loadout-kit-save"), Disabled = true };
        _save.OnPressed += _ => OnSave?.Invoke(_sheet.KitPicks());

        Contents.AddChild(new BoxContainer
        {
            Orientation = BoxContainer.LayoutOrientation.Vertical,
            SeparationOverride = 8,
            Children =
            {
                _sheet,
                new BoxContainer
                {
                    Orientation = BoxContainer.LayoutOrientation.Horizontal,
                    SeparationOverride = 6,
                    Children = { _status, clear, _save },
                },
            },
        });
    }

    public void SetPicks(IReadOnlyList<LoadoutKitPick> picks, bool saved, string? pin)
    {
        _sheet.Pin = pin;
        _sheet.SetKitPicks(picks);
        _save.Disabled = string.IsNullOrWhiteSpace(CharacterName);
        _status.Text = saved ? Loc.GetString("loadout-kit-saved") : string.Empty;
    }
}
