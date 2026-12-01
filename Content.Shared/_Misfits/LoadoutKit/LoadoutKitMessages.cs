// #Cythisiax Added - Custom loadout kit messages. The lobby kit builder asks the server for the kit a
// character has saved for a job, and sends it back when the player hits save. The server checks every
// pick against the kit list before it keeps it. It also says which rank pin the character wears in that
// role, so the sheet can grey out gear above that pin.

using Robust.Shared.Serialization;

namespace Content.Shared._Misfits.LoadoutKit;

[Serializable, NetSerializable]
public sealed record LoadoutKitPick(string Slot, string Item)
{
    // picked "Nothing" on a faction that swaps gear, the role spawns with that spot left empty
    public const string Empty = "Empty";
}

[Serializable, NetSerializable]
public sealed class RequestLoadoutKitEvent(string characterName, string job) : EntityEventArgs
{
    public readonly string CharacterName = characterName;
    public readonly string Job = job;
}

[Serializable, NetSerializable]
public sealed class SaveLoadoutKitEvent(string characterName, string job, List<LoadoutKitPick> picks) : EntityEventArgs
{
    public readonly string CharacterName = characterName;
    public readonly string Job = job;
    public readonly List<LoadoutKitPick> Picks = picks;
}

[Serializable, NetSerializable]
public sealed class LoadoutKitStateEvent(string characterName, string job, List<LoadoutKitPick> picks, bool saved, string? pin = null) : EntityEventArgs
{
    public readonly string CharacterName = characterName;
    public readonly string Job = job;
    public readonly List<LoadoutKitPick> Picks = picks;

    // true when this answers a save, so the window can say it went through
    public readonly bool Saved = saved;

    // #Cythisiax Added - the rank pin they wear in this role, null when the role has none
    public readonly string? Pin = pin;
}
