using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Maple2.Server.Core.Network;

// What this server tells the server list of a client before anybody logs in (extension bit ServerInfo; the MS2Godot client's
// docs/server-info.md): a text, a picture, the addresses of its Discord and website, how many players are online, and the rates while they are raised.
// SERVER_INFO names a JSON file with it. File and picture are read once, at the start, and every ask is answered from memory.
public sealed class ServerInfo {
    public const string Setting = "SERVER_INFO";

    // What the client takes; it leaves out what is past them, so such a file stops the start instead.
    public const int MaxText = 160, MaxAddress = 200, MaxPicture = 512 << 10, MaxWide = 1024, MaxHigh = 512, MaxPlayers = 99_999;
    private const int MaxFile = 64 << 10, MaxMarks = 4;

    // The one of this process, null for none. Set at the start only.
    public static ServerInfo? Current { get; internal set; }

    public string Text { get; private init; } = "";
    public string Discord { get; private init; } = "";
    public string Website { get; private init; } = "";
    // False when the owner keeps the number of players to themselves.
    public bool ShowsPlayers { get; private init; }
    // False when the owner does not want the rates (experience, mesos, drops) in the list. At 1x they are never told.
    public bool ShowsRates { get; private init; }
    // How many players the server is for, as its owner says; null when the file does not say it.
    public int? Most { get; private init; }

    // The PNG as it is in the folder, and its SHA-256, by which a client knows that it has it from before. Empty for none.
    public byte[] Picture { get; private init; } = [];
    public byte[] PictureHash { get; private init; } = [];

    // Reads the file the setting names into Current. One line for the console when it can not be shown: the server then does
    // not start, so its owner sees the mistake and not the players.
    public static string? Problem() {
        Current = Read(Environment.GetEnvironmentVariable(Setting), out string? problem);
        return problem;
    }

    public static ServerInfo? Read(string? path, out string? problem) {
        problem = null;
        path = path?.Trim() ?? "";
        if (path.Length == 0) {
            return null;
        }
        try {
            byte[] bytes = Bytes(path, MaxFile);
            int mark = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
            using JsonDocument document = JsonDocument.Parse(bytes.AsMemory(mark),
                new JsonDocumentOptions { MaxDepth = 4, CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });

            string text = "", discord = "", website = "", picture = "";
            bool players = true, rates = true;
            int? most = null;
            foreach (JsonProperty entry in document.RootElement.EnumerateObject()) {
                switch (entry.Name) {
                    case "text":
                        text = TextOf(entry);
                        break;
                    case "discord":
                        discord = AddressOf(entry, "discord.gg", "discord.com");
                        break;
                    case "website":
                        website = AddressOf(entry);
                        break;
                    case "picture":
                        picture = entry.Value.GetString() ?? "";
                        break;
                    case "players":
                        players = entry.Value.GetBoolean();
                        break;
                    case "rates":
                        rates = entry.Value.GetBoolean();
                        break;
                    case "most":
                        most = entry.Value.GetInt32();
                        if (most is < 1 or > MaxPlayers) {
                            throw new FormatException($"most is {most}, it goes from 1 to {MaxPlayers}");
                        }
                        break;
                    default: // a mistyped name would be left out without a word
                        throw new FormatException($"'{entry.Name}' is none of text, picture, discord, website, players, rates and most");
                }
            }

            byte[] png = [];
            if (picture.Length > 0) {
                png = Bytes(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)) ?? "", picture), MaxPicture);
                if (PictureFault(png) is { } fault) {
                    throw new FormatException($"picture {picture}: {fault}");
                }
            }
            return new ServerInfo {
                Text = text,
                Discord = discord,
                Website = website,
                ShowsPlayers = players,
                ShowsRates = rates,
                Most = players ? most : null,
                Picture = png,
                PictureHash = png.Length > 0 ? SHA256.HashData(png) : [],
            };
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or InvalidOperationException
            or ArgumentException or NotSupportedException) {
            problem = $"{Setting}: {path}: {ex.Message}";
            return null;
        }
    }

    private static byte[] Bytes(string path, int most) {
        using FileStream file = System.IO.File.OpenRead(path);
        if (file.Length > most) {
            throw new FormatException($"{Path.GetFileName(path)} has {file.Length} bytes, at most {most} are taken");
        }
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    private static string TextOf(JsonProperty entry) {
        string text = (entry.Value.GetString() ?? "").Trim();
        if (text.Length > MaxText) {
            throw new FormatException($"{entry.Name} has {text.Length} characters, at most {MaxText} are taken");
        }
        if (!Shows(text)) {
            throw new FormatException($"{entry.Name} has a line break or characters that do not show, or nothing else than blanks; it is one paragraph of plain text");
        }
        return text;
    }

    // The client shows the whole address and opens nothing but a plain https one. A name in another alphabet is written
    // as its xn-- form, which is what the client shows of it. With sites given it is of one of them: a button that bears
    // their name opens nothing else.
    private static string AddressOf(JsonProperty entry, params string[] sites) {
        string address = (entry.Value.GetString() ?? "").Trim();
        if (address.Length == 0) {
            return "";
        }
        int end = address.Length > 8 ? address.AsSpan(8).IndexOfAny('/', '?', '#') : -1;
        ReadOnlySpan<char> host = address.Length <= 8 ? "" : end < 0 ? address.AsSpan(8) : address.AsSpan(8, end);
        if (address.Length > MaxAddress || !address.StartsWith("https://", StringComparison.Ordinal) || address.AsSpan().IndexOfAnyExceptInRange('!', '~') >= 0
            || address.Contains('\\') || host.IndexOfAny('@', '%') >= 0 || !host.Contains('.')
            || !Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) || uri.HostNameType != UriHostNameType.Dns
            || !IsSite(uri.IdnHost) || Written(uri) is not { Length: <= MaxAddress } written || new Uri(written).AbsoluteUri != written) {
            throw new FormatException($"{entry.Name} '{address}' is no address the client opens: https:// and the name of a site on the internet, at most {MaxAddress} plain characters");
        }
        if (sites.Length > 0 && (!sites.Contains(uri.IdnHost) || !uri.IsDefaultPort)) {
            throw new FormatException($"{entry.Name} '{address}' is no address of {string.Join(" or ", sites)}; any other page belongs in website");
        }
        return address;
    }

    // The form the client makes of an address, whose length counts there: a '"' becomes %22.
    private static string Written(Uri uri) => "https://" + uri.IdnHost + (uri.IsDefaultPort ? "" : ":" + uri.Port.ToString(CultureInfo.InvariantCulture))
        + uri.GetComponents(UriComponents.PathAndQuery | UriComponents.Fragment, UriFormat.UriEscaped);

    // A name a browser looks up on the internet: none of the own network, and no last part that it would read as a number.
    private static bool IsSite(string host) {
        string[] parts = host.Split('.');
        return host.Length <= 253 && parts.Length > 1 && parts.All(part => part.Length is > 0 and <= 63 && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            && !char.IsAsciiDigit(parts[^1][0]) && parts[^1] is not ("local" or "localhost");
    }

    // No character that hides, breaks the line or turns the writing direction, no pile of marks over one letter, and not blanks
    // alone: the Hangul fillers and the empty braille pattern count as such.
    private static bool Shows(string text) {
        int marks = 0;
        bool seen = text.Length == 0;
        foreach (Rune rune in text.EnumerateRunes()) {
            UnicodeCategory category = Rune.GetUnicodeCategory(rune);
            if (rune.Value == 0xFFFD || category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned) {
                return false;
            }
            bool mark = category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark;
            marks = mark ? marks + 1 : 0;
            if (marks > MaxMarks) {
                return false;
            }
            seen |= !mark && category != UnicodeCategory.SpaceSeparator && rune.Value is not (0x115F or 0x1160 or 0x3164 or 0xFFA0 or 0x2800);
        }
        return seen;
    }

    // Whether the client takes the picture: a whole PNG whose size, read from its header, is within the limits.
    private static string? PictureFault(ReadOnlySpan<byte> png) {
        ReadOnlySpan<byte> start = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52];
        if (png.Length < 33 || !png.StartsWith(start)) {
            return "it is no PNG";
        }
        uint wide = BinaryPrimitives.ReadUInt32BigEndian(png[16..]), high = BinaryPrimitives.ReadUInt32BigEndian(png[20..]);
        if (wide == 0 || high == 0 || wide > MaxWide || high > MaxHigh) {
            return $"it is {wide} x {high}, at most {MaxWide} x {MaxHigh} are taken";
        }
        bool pixels = false;
        for (long at = 8; at <= png.Length - 12;) {
            long length = BinaryPrimitives.ReadUInt32BigEndian(png[(int) at..]);
            if (length > png.Length - at - 12) {
                break;
            }
            ReadOnlySpan<byte> type = png.Slice((int) at + 4, 4);
            pixels |= type.SequenceEqual("IDAT"u8);
            if (type.SequenceEqual("IEND"u8)) {
                return pixels ? null : "it has no pixels";
            }
            at += 12 + length;
        }
        return "it is cut off";
    }
}
