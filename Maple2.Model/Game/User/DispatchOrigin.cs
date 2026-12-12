using System.Numerics;

namespace Maple2.Model.Game;

// A quest's directAccept/directComplete dispatch or a guide window move took the player from field FromMapId at
// Position to field ToMapId. The way out of such a field is a contents guide portal (PortalType.ContentsGuide) with
// no target map, which leads back to where the player came from.
public record DispatchOrigin(int ToMapId, int FromMapId, Vector3 Position);
