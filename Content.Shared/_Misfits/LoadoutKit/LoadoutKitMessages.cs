// #Cythisiax Added - Custom loadout kit messages. The lobby kit builder asks the server for the kit a
// character has saved for a job, and sends it back when the player hits save. The server checks every
// pick against the kit list before it keeps it.

using Robust.Shared.Serialization;

namespace Content.Shared._Misfits.LoadoutKit;

[Serializable, NetSerializable]
public sealed record LoadoutKitPick(string Slot, string Item);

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
public sealed class LoadoutKitStateEvent(string characterName, string job, List<LoadoutKitPick> picks, bool saved) : EntityEventArgs
{
    public readonly string CharacterName = characterName;
    public readonly string Job = job;
    public readonly List<LoadoutKitPick> Picks = picks;

    // true when this answers a save, so the window can say it went through
    public readonly bool Saved = saved;
}
