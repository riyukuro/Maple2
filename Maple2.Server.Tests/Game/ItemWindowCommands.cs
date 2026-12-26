using System;
using Maple2.Tools;

namespace Maple2.Server.Tests.Game;

// The item windows' request numbers as the client of the tests sends them. The tests name the Korean client's number;
// the global client counts without the requests it does not have.
internal static class ItemWindowCommands {
    // ItemMergeOptionDialog: no load request (0) and no choice (4).
    public static byte Merge(byte command) {
        if (!ClientVersion.IsGms2) {
            return command;
        }
        return command switch {
            1 => 0,
            2 => 1,
            3 => 2,
            6 => 4,
            7 => 5,
            _ => throw new ArgumentException($"the global client has no merge request {command}"),
        };
    }

    // The GM's buttons of the attribute change window.
    public static byte ChangeAttributesDebug => (byte) (ClientVersion.IsGms2 ? 5 : 7);

    // The answer of the attribute change window that carries an error.
    public static byte ChangeAttributesError => (byte) (ClientVersion.IsGms2 ? 4 : 5);
}
