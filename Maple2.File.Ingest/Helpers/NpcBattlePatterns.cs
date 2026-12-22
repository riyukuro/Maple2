using System.Globalization;
using System.Xml.Linq;

namespace Maple2.File.Ingest.Helpers;

// How the npcs of recorded fights cast (ServerData/NpcBattlePatterns.xml, embedded in the ingest; its header says how each
// value was counted). RebuiltNpcAi makes a tree of each.
public static class NpcBattlePatterns {
    public const string File = "ServerData/NpcBattlePatterns.xml";

    // One cast, or a chain of casts that always follow each other. Hp: the health window in percent. Link: the stand
    // between the casts of a chain; Rest: the stand after the move, null when too few were recorded.
    public record Move((int Id, short Level)[] Skills, int Weight, int MaxHp, int MinHp, int Link, int? Rest);

    // Stays: the npc never walked in its recorded fights.
    public record Pattern(int NpcId, int Casts, bool Stays, Move[] Moves);

    public static Dictionary<int, Pattern> Read() {
        using Stream stream = typeof(NpcBattlePatterns).Assembly.GetManifestResourceStream(File)
                              ?? throw new FileNotFoundException($"{File} is not embedded in the ingest");
        return Read(XDocument.Load(stream));
    }

    public static Dictionary<int, Pattern> Read(XDocument document) {
        var patterns = new Dictionary<int, Pattern>();
        foreach (XElement npc in document.Root!.Elements("npc")) {
            int id = Int(npc, "id");
            Move[] moves = npc.Elements("move").Select(move => ReadMove(id, move)).ToArray();
            if (moves.Length == 0 || !patterns.TryAdd(id, new Pattern(id, Int(npc, "casts"), npc.Attribute("stays")?.Value == "1", moves))) {
                throw new InvalidDataException($"{File}: npc {id} has no move or is listed twice");
            }
        }
        return patterns;
    }

    private static Move ReadMove(int npcId, XElement move) {
        (int, short)[] skills = move.Attribute("skills")!.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(skill => {
            string[] parts = skill.Split(':');
            return (int.Parse(parts[0], CultureInfo.InvariantCulture), short.Parse(parts[1], CultureInfo.InvariantCulture));
        }).ToArray();
        int[] hp = (move.Attribute("hp")?.Value ?? "100-0").Split('-').Select(value => int.Parse(value, CultureInfo.InvariantCulture)).ToArray();
        int weight = Int(move, "weight");
        if (skills.Length == 0 || weight <= 0 || hp.Length != 2 || hp[0] > 100 || hp[1] < 0 || hp[0] <= hp[1]) {
            throw new InvalidDataException($"{File}: npc {npcId} has a move with no skill, no weight or an empty health window: {move}");
        }
        return new Move(skills, weight, hp[0], hp[1], move.Attribute("link") == null ? 0 : Int(move, "link"),
            move.Attribute("rest") == null ? null : Int(move, "rest"));
    }

    private static int Int(XElement element, string name) =>
        int.Parse(element.Attribute(name)?.Value ?? throw new InvalidDataException($"{File}: <{element.Name}> has no {name}"), CultureInfo.InvariantCulture);
}
