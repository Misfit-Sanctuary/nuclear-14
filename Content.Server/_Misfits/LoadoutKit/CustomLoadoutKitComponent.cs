// #Cythisiax Added - The pocket kit a player spawns with when they built one in the lobby. It holds
// the items they picked, using it in hand spawns them all and the kit is used up.

using Robust.Shared.Prototypes;

namespace Content.Server._Misfits.LoadoutKit;

[RegisterComponent]
public sealed partial class CustomLoadoutKitComponent : Component
{
    [DataField]
    public List<EntProtoId> Items = new();
}
