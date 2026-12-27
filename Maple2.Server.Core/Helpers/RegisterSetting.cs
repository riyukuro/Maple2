using Maple2.Server.Core.Constants;
using Serilog;

namespace Maple2.Server.Core.Helpers;

// What World and Login say at their start about an MS2_REGISTER that lets nobody make an account without being "off".
public static class RegisterSetting {
    public static void Warn() {
        if (Problem(Environment.GetEnvironmentVariable("MS2_REGISTER"), Target.ServerExtensions) is { } problem) {
            Log.Warning("{Problem}", problem);
        }
    }

    // Null when the setting does what it says.
    public static string? Problem(string? value, bool serverExtensions) {
        switch (Target.ParseRegister(value)) {
            case RegisterMode.Off when !"off".Equals(value?.Trim(), StringComparison.OrdinalIgnoreCase):
                return $"MS2_REGISTER is \"{value?.Trim()}\", which is not login, window or off. It counts as off: nobody can make an account";
            case RegisterMode.Window when !serverExtensions:
                return "MS2_REGISTER is window and SERVER_EXTENSIONS is false: no client is offered the request, so nobody can make an account";
            default:
                return null;
        }
    }
}
