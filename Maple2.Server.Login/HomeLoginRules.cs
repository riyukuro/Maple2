using System.Collections.Generic;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Server.Login;

// Where a login on a saved home map is opened. A home is an instance field: the World sends every move into one to the
// instanced Game server, so the home of an owner has one copy there. A login used to get a channel, and that channel
// opened a second copy of the home next to it: its furniture edits, visitors and events were not the ones of the home
// reached by its portal.
public static class HomeLoginRules {
    // Whether the character logs in to its own home on the instanced Game server: its saved map is its own indoor home
    // map and an instance field of the home kind. All indoor homes share one map, so a character saved in any home
    // logs in to its own (as the channel login did before); the home it visited is not kept.
    public static bool EntersOwnHome(int savedMapId, int ownHomeMapId, IReadOnlyDictionary<int, InstanceFieldMetadata> instanceFields) {
        return savedMapId != 0 && savedMapId == ownHomeMapId
            && instanceFields.TryGetValue(savedMapId, out InstanceFieldMetadata? field) && field.Type == InstanceType.ugcMap;
    }
}
