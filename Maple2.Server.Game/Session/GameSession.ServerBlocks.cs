using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model.ServerBlocks;

namespace Maple2.Server.Game.Session;

// The blocks of this server's own features (the extension ServerBlocks, offered only while a feature is registered). A
// session without the extension has none of this.
public partial class GameSession {
    // Presses on everything of this server together, its windows too: 10 a second, the client itself stops at 5.
    public const int PressBurst = ServerBlockLimits.PressesPerSecond;
    public const long PressRefillMs = 1000 / ServerBlockLimits.PressesPerSecond;
    // What the client tells of what it shows: at most once in 2 s for each panel and place.
    public const int SightBurst = 2 * (ServerBlockLimits.HudPanels + ServerBlockLimits.Places);
    public const long SightRefillMs = 2000 / (ServerBlockLimits.HudPanels + ServerBlockLimits.Places);

    private TokenBucket? presses;
    private TokenBucket? sights;
    private ServerBlockRequest.Hello? blockHello;
    private bool blockHelloRead;
    // The client runs with the pack this server offers now, so a panel can be named instead of sent.
    private bool hasPack;

    // Null when the client did not agree on the extension, or did not say what it knows.
    public ServerBlockManager? Blocks { get; private set; }

    public bool TakesPress(long now) =>
        LazyInitializer.EnsureInitialized(ref presses, () => new TokenBucket(PressBurst, PressRefillMs)).TryTake(now, out _);

    // size: of the message from its kind byte on.
    internal bool TakesBlockRequest(byte kind, int size) {
        if (kind == ServerBlockRequest.HelloKind || size > ServerBlockRequest.SizeOf(kind)) {
            return false;
        }
        return kind == ServerBlockRequest.PressKind
            ? TakesPress(Environment.TickCount64)
            : LazyInitializer.EnsureInitialized(ref sights, () => new TokenBucket(SightBurst, SightRefillMs)).TryTake(Environment.TickCount64, out _);
    }

    // The client says what it knows right before its key, so that words can go out before the field. Read once.
    public override bool TakesEarly(RecvOp op, IByteReader reader) {
        if (op == RecvOp.Extension && Extensions.Has(ServerExtension.ServerBlocks) && Extensions.Has(ServerExtension.ServerData)
            && reader.Available == 2 + ServerData.HashSize && reader.Peek<ushort>() == ((ushort) ExtensionCommand.ServerData | 1 << 8)) {
            reader.Read<ushort>();
            hasPack = ServerData.Current?.Is(reader.ReadBytes(ServerData.HashSize)) == true;
            return true;
        }
        if (op != RecvOp.Extension || blockHelloRead || !Extensions.Has(ServerExtension.ServerBlocks) || reader.Available < 2
            || reader.Peek<ushort>() != ((ushort) ExtensionCommand.ServerBlocks | ServerBlockRequest.HelloKind << 8)) {
            return false;
        }
        blockHelloRead = true;
        if (reader.Available - 1 <= ServerBlockLimits.Hello) {
            reader.Read<ExtensionCommand>();
            blockHello = ServerBlockRequest.Read(reader.ReadBytes(reader.Available)) as ServerBlockRequest.Hello;
        }
        return true;
    }

    // Before the field: each feature shows and says what it has for this player.
    private void StartBlocks() {
        if (blockHello == null || Blocks != null || !ServerBlockFeatures.Any) {
            return;
        }
        var blocks = new ServerBlockManager(blockHello, Send, () => Environment.TickCount64, hasPack: hasPack);
        ServerBlockFeatures.Start(this, blocks);
        Blocks = blocks;
        blocks.Update(inField: false);
    }

    internal void UpdateBlocks() => Blocks?.Update(State == SessionState.Connected);

    // The line is back, but values and marks sent meanwhile were not kept (Session.OfConnection).
    protected override void OnResumed() {
        base.OnResumed();
        Blocks?.SendAgain();
    }
}
