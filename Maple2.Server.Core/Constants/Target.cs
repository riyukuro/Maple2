using System.Net;
using Maple2.Tools;

namespace Maple2.Server.Core.Constants;

public static class Target {
    public const string SERVER_NAME = "Paperwood";
    // The same LOCALE setting the ingest filtered the data by; an unknown value stops the server.
    public static readonly string LOCALE = Locale.Read();

    public static readonly IPAddress LoginIp = IPAddress.Loopback;
    public static readonly ushort LoginPort = 20001;

    public static readonly ushort GrpcLoginPort = 21000;

    public static readonly IPAddress GameIp = IPAddress.Loopback;
    public static readonly ushort BaseGamePort = 20002;

    public static readonly string GrpcGameIp = IPAddress.Loopback.ToString();

    public static readonly Uri WebUri = new("http://localhost");

    public static readonly IPAddress GrpcWorldIp = IPAddress.Loopback;
    public static readonly ushort GrpcWorldPort = 21001;
    public static readonly Uri GrpcWorldUri = new($"http://{GrpcWorldIp}:{GrpcWorldPort}");

    public static readonly ushort BaseGrpcChannelPort = 21002;

    public static readonly bool InstancedContent = false;

    // CASH_TEST_CATALOG=true turns on the test cash shop catalog (CashTestCatalog): the cash shop window lists its test products,
    // shows the merets as its balance and buys and gifts them. Off, the window lists nothing and a buy is not read.
    public static bool CashTestCatalog = false;

    // SERVER_EXTENSIONS=false keeps the hello at its retail 19 bytes, so no client is offered an extension (the extension
    // handshake, Network/ServerExtensions.cs). On, only clients that answer the offer get anything beyond retail packets.
    public static bool ServerExtensions = true;

    // LOGIN_TICKET_URL: the HTTPS address of the web server's ticket endpoint (POST /login/ticket). Set, login
    // connections offer the WebLogin extension with it; an address that is not https is ignored.
    public static string LoginTicketUrl = "";

    // PASSWORD_LOGIN=false refuses a login that carries a password (the original client's login dialog); only ticket
    // logins (web login, a launcher's ticket) get in then.
    public static bool PasswordLogin = true;

    // MS2_REGISTER, read by World and Login: how an account is made (RegisterMode). Login connections offer the Register
    // extension unless it is off.
    public static RegisterMode Register = ParseRegister(Environment.GetEnvironmentVariable("MS2_REGISTER"));

    // Where a client that takes tickets asks for an account: beside the ticket endpoint. Empty without one.
    public static string RegisterUrl => LoginTicketUrl.Length > 0 ? new Uri(new Uri(LoginTicketUrl), "register").AbsoluteUri : "";

    // A text that is none of the three makes no accounts: a typing mistake must not open a server that was to be closed.
    public static RegisterMode ParseRegister(string? value) {
        return value?.Trim().ToLowerInvariant() switch {
            null or "" or "login" => RegisterMode.Login,
            "window" => RegisterMode.Window,
            _ => RegisterMode.Off,
        };
    }

    // LOGIN_TRIES_PER_ADDRESS: the wrong passwords one address (an IPv6 /56) may send in five minutes, over all ids and
    // both logins, before its tries are refused; 0 = no limit per address. The limits per id stay (LoginTryLimiter).
    public static readonly int LoginTriesPerAddress = 60;

    // NEW_ACCOUNTS_PER_ADDRESS: the accounts one address (an IPv6 /56) may make in a day by logging in with a new id
    // or by asking for one; 0 = no limit.
    public static readonly int NewAccountsPerAddress = 20;

    // The connection limits of the Login server and of each Game server (Network/ConnectionLimits.cs); 0 is no limit.
    // LOGIN_WAIT_SECONDS: the time a new connection has to log in. MAX_CONNECTIONS: the open connections in total,
    // MAX_CONNECTIONS_PER_IP: from one address, MAX_WAITING_PER_IP: from one address without a login.
    public static TimeSpan LoginWait = TimeSpan.FromSeconds(30);
    public static int MaxConnections = 3000;
    public static int MaxConnectionsPerIp = 200;
    public static int MaxWaitingPerIp = 20;

    // SESSION_HOLD_SECONDS: how long a Game server holds the character of a client whose connection was lost and that
    // agreed on the SessionResume extension; 0 = never, and the extension is not offered.
    public static TimeSpan SessionHold = TimeSpan.FromSeconds(60);

    // PACKET_COMPRESSION=false: the Game server does not offer the PacketCompression extension. It costs the server a
    // little time per packet and about 300 KB per player whose client takes it.
    public static bool PacketCompression = true;

    // SERVER_WINDOWS: a folder of event boards (*.json), which the Game server shows in windows it describes itself, to
    // clients that take the ServerWindows extension. Empty (the default) offers nothing.
    public static string ServerWindows = "";

    // Players a game channel is meant to hold, for the server list's traffic. Neither the client nor the KR data
    // names a number, so CHANNEL_CAPACITY sets it.
    public static readonly int ChannelCapacity = 200;

    // Who may open a design lab room (the /designlab command): DESIGN_LAB=gm (unset or unknown: GM accounts only), "all"
    // (every player from DesignLabRules.MinLevel) or "off" (nobody).
    public static readonly DesignLabAccess DesignLab = ParseDesignLab(Environment.GetEnvironmentVariable("DESIGN_LAB"));

    // The design lab rooms a game channel holds at once (DESIGN_LAB_ROOMS); a new room past it is refused.
    public static readonly int DesignLabRooms = 50;

    public static DesignLabAccess ParseDesignLab(string? value) {
        return value?.Trim().ToLowerInvariant() switch {
            "all" => DesignLabAccess.All,
            "off" => DesignLabAccess.Off,
            _ => DesignLabAccess.Gm,
        };
    }

    // Address every listener binds to. MS2_BIND_IP unset or not an IP address = loopback only; "0.0.0.0" = all interfaces.
    public static readonly IPAddress BindAddress =
        IPAddress.TryParse(Environment.GetEnvironmentVariable("MS2_BIND_IP"), out IPAddress? bindAddress) ? bindAddress : IPAddress.Loopback;

    // Address the internal gRPC listeners (World, Login, each Game server) bind to: GRPC_BIND_IP, see ParseGrpcBindAddress.
    public static readonly IPAddress GrpcBindAddress;

    // GRPC_SECRET: set to the same text on every server, the internal gRPC calls carry it and a server refuses a call
    // without it (Network/GrpcSecret.cs). Empty = not checked.
    public static readonly string GrpcSecret = Environment.GetEnvironmentVariable("GRPC_SECRET")?.Trim() ?? string.Empty;

    // The internal calls have no login: whoever reaches a gRPC port can use them. So the gRPC listeners do not follow
    // MS2_BIND_IP, which opens the client ports, past loopback without a GRPC_BIND_IP. The exception is a container
    // whose peers (GRPC_WORLD_IP, GRPC_LOGIN_IP, GRPC_GAME_IP) are other hosts, as in compose.yml: its servers reach
    // each other over the compose network only, so it listens where MS2_BIND_IP says. With host networking the peers
    // are loopback, and so is the listener.
    public static IPAddress ParseGrpcBindAddress(string? value, bool isContainer, IPAddress bindAddress, params string?[] peers) {
        if (IPAddress.TryParse(value?.Trim(), out IPAddress? address)) {
            return address;
        }
        return IPAddress.IsLoopback(bindAddress) || (isContainer && peers.Any(OtherHost)) ? bindAddress : IPAddress.Loopback;
    }

    // True when a peer setting names another host than this one's loopback; unset is loopback.
    public static bool OtherHost(string? peer) {
        peer = peer?.Trim();
        if (string.IsNullOrEmpty(peer) || peer.Equals("localhost", StringComparison.OrdinalIgnoreCase)) {
            return false;
        }
        return !IPAddress.TryParse(peer, out IPAddress? address) || !IPAddress.IsLoopback(address);
    }

    // The networks whose players are at a PC bang (grade 1): PCBANG_IP_RANGES, a comma list of CIDR networks
    // ("203.0.113.0/24,198.51.100.7/32"). Unset = none, so no player gets the PC bang bonus but by the pcbang command.
    public static readonly IReadOnlyList<IPNetwork> PcBangNetworks = ParseNetworks(Environment.GetEnvironmentVariable("PCBANG_IP_RANGES"));

    public static IReadOnlyList<IPNetwork> ParseNetworks(string? value) {
        var networks = new List<IPNetwork>();
        foreach (string part in (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            if (IPNetwork.TryParse(part, out IPNetwork network)) {
                networks.Add(network);
            } else if (IPAddress.TryParse(part, out IPAddress? address)) {
                networks.Add(new IPNetwork(address, address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128));
            }
        }
        return networks;
    }

    static Target() {
        if (IPAddress.TryParse(Environment.GetEnvironmentVariable("LOGIN_IP"), out IPAddress? loginIpAddress)) {
            LoginIp = loginIpAddress;
        }
        if (ushort.TryParse(Environment.GetEnvironmentVariable("LOGIN_PORT"), out ushort loginPortOverride)) {
            LoginPort = loginPortOverride;
        }
        if (ushort.TryParse(Environment.GetEnvironmentVariable("GRPC_LOGIN_PORT"), out ushort grpcLoginPortOverride)) {
            GrpcLoginPort = grpcLoginPortOverride;
        }
        if (ushort.TryParse(Environment.GetEnvironmentVariable("GAME_PORT_BASE"), out ushort gamePortBaseOverride)) {
            BaseGamePort = gamePortBaseOverride;
        }
        if (ushort.TryParse(Environment.GetEnvironmentVariable("GRPC_CHANNEL_PORT_BASE"), out ushort grpcChannelPortBaseOverride)) {
            BaseGrpcChannelPort = grpcChannelPortBaseOverride;
        }

        if (IPAddress.TryParse(Environment.GetEnvironmentVariable("GAME_IP"), out IPAddress? gameIpAddress)) {
            GameIp = gameIpAddress;
        }

        string? grpcGameIpEnv = Environment.GetEnvironmentVariable("GRPC_GAME_IP");
        if (IPAddress.TryParse(grpcGameIpEnv, out IPAddress? grpcGameIpAddress)) {
            GrpcGameIp = grpcGameIpAddress.ToString();
        }

        string? grpcWorldIpEnv = Environment.GetEnvironmentVariable("GRPC_WORLD_IP");
        if (IPAddress.TryParse(grpcWorldIpEnv, out IPAddress? grpcWorldIpOverride)) {
            GrpcWorldIp = grpcWorldIpOverride;
        }

        if (ushort.TryParse(Environment.GetEnvironmentVariable("GRPC_WORLD_PORT"), out ushort grpcWorldPortOverride)) {
            GrpcWorldPort = grpcWorldPortOverride;
        }

        GrpcWorldUri = new Uri($"http://{GrpcWorldIp}:{GrpcWorldPort}");

        bool isDocker = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true";
        if (isDocker) {
            grpcWorldIpEnv ??= IPAddress.Loopback.ToString();
            GrpcWorldUri = new Uri($"http://{grpcWorldIpEnv}:{GrpcWorldPort}");
            if (!string.IsNullOrEmpty(grpcGameIpEnv)) {
                GrpcGameIp = grpcGameIpEnv;
            }
        }

        GrpcBindAddress = ParseGrpcBindAddress(Environment.GetEnvironmentVariable("GRPC_BIND_IP"), isDocker, BindAddress,
            grpcWorldIpEnv, Environment.GetEnvironmentVariable("GRPC_LOGIN_IP"), grpcGameIpEnv);

        string webIP = Environment.GetEnvironmentVariable("WEB_IP") ?? "localhost";
        string webPort = Environment.GetEnvironmentVariable("WEB_PORT") ?? "4000";

        if (Uri.TryCreate($"http://{webIP}:{webPort}", UriKind.Absolute, out Uri? webUriOverride)) {
            WebUri = webUriOverride;
        }

        if (bool.TryParse(Environment.GetEnvironmentVariable("INSTANCED_CONTENT"), out bool instancedOverride)) {
            InstancedContent = instancedOverride;
        }

        if (bool.TryParse(Environment.GetEnvironmentVariable("CASH_TEST_CATALOG"), out bool cashTestCatalog)) {
            CashTestCatalog = cashTestCatalog;
        }

        if (bool.TryParse(Environment.GetEnvironmentVariable("SERVER_EXTENSIONS"), out bool serverExtensions)) {
            ServerExtensions = serverExtensions;
        }

        if (bool.TryParse(Environment.GetEnvironmentVariable("PACKET_COMPRESSION"), out bool packetCompression)) {
            PacketCompression = packetCompression;
        }

        ServerWindows = Environment.GetEnvironmentVariable("SERVER_WINDOWS")?.Trim() ?? "";

        if (Uri.TryCreate(Environment.GetEnvironmentVariable("LOGIN_TICKET_URL"), UriKind.Absolute, out Uri? ticketUrl)
            && ticketUrl.Scheme == Uri.UriSchemeHttps) {
            LoginTicketUrl = ticketUrl.AbsoluteUri;
        }

        if (bool.TryParse(Environment.GetEnvironmentVariable("PASSWORD_LOGIN"), out bool passwordLogin)) {
            PasswordLogin = passwordLogin;
        }

        if (int.TryParse(Environment.GetEnvironmentVariable("LOGIN_TRIES_PER_ADDRESS"), out int loginTries) && loginTries >= 0) {
            LoginTriesPerAddress = loginTries;
        }

        if (int.TryParse(Environment.GetEnvironmentVariable("NEW_ACCOUNTS_PER_ADDRESS"), out int newAccounts) && newAccounts >= 0) {
            NewAccountsPerAddress = newAccounts;
        }

        if (int.TryParse(Environment.GetEnvironmentVariable("CHANNEL_CAPACITY"), out int channelCapacity) && channelCapacity > 0) {
            ChannelCapacity = channelCapacity;
        }

        SessionHold = ParseSessionHold(Environment.GetEnvironmentVariable("SESSION_HOLD_SECONDS"));
        LoginWait = ParseLoginWait(Environment.GetEnvironmentVariable("LOGIN_WAIT_SECONDS"));
        MaxConnections = Limit("MAX_CONNECTIONS", MaxConnections);
        MaxConnectionsPerIp = Limit("MAX_CONNECTIONS_PER_IP", MaxConnectionsPerIp);
        MaxWaitingPerIp = Limit("MAX_WAITING_PER_IP", MaxWaitingPerIp);

        if (int.TryParse(Environment.GetEnvironmentVariable("DESIGN_LAB_ROOMS"), out int designLabRooms) && designLabRooms >= 0) {
            DesignLabRooms = designLabRooms;
        }
    }

    // A day at most: a timer takes no wait of more than 49 days.
    public static TimeSpan ParseLoginWait(string? value) => TimeSpan.FromSeconds(Math.Min(ParseLimit(value, 30), 24 * 60 * 60));

    // Ten minutes at most: a held character keeps its place on the map and in its party.
    public static TimeSpan ParseSessionHold(string? value) => TimeSpan.FromSeconds(Math.Min(ParseLimit(value, 60), 10 * 60));

    private static int Limit(string name, int standard) => ParseLimit(Environment.GetEnvironmentVariable(name), standard);

    // A limit's setting: a whole number from 0 (no limit) on; anything else keeps the default.
    private static int ParseLimit(string? value, int standard) => int.TryParse(value, out int limit) && limit >= 0 ? limit : standard;
}

public enum RegisterMode {
    // A first login with a new id makes its account, and so does a request (the Register extension).
    Login,
    // Only a request makes an account; a new id is refused at the login as a wrong password is.
    Window,
    // Nobody can make an account.
    Off,
}

public enum DesignLabAccess {
    Gm,
    All,
    Off,
}
