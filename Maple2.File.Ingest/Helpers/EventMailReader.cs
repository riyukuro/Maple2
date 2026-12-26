using System.Globalization;
using System.Xml;
using Maple2.File.IO;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Helpers;

// The values of the CharacterFirstConnect and SendMail rows, both server only. A row without a mail is not stored.
public static class EventMailReader {
    // value1: the id of a string/systemmailcontent row.
    public static CharacterFirstConnectMail? FirstConnect(string? value1) {
        return int.TryParse(value1?.Trim(), out int contentId) && contentId > 0 ? new CharacterFirstConnectMail(contentId) : null;
    }

    // value1 the players (ReturnUser), value2 "<systemmailcontent id>,<mail kind>" (no kind: a system mail), value3
    // the days. Only a kind whose content the client reads as a systemmailcontent id is kept (CMailInfo::Read: 3 and
    // 101); a ReturnUser row needs days.
    public static SendMailEvent? SendMail(string? value1, string? value2, string? value3) {
        string target = value1?.Trim() ?? string.Empty;
        string[] mail = (value2 ?? string.Empty).Split(',', StringSplitOptions.TrimEntries);
        if (target.Length == 0 || !int.TryParse(mail[0], out int contentId) || contentId <= 0) {
            return null;
        }
        var kind = MailType.System;
        if (mail.Length > 1) {
            if (!byte.TryParse(mail[1], out byte value) || (MailType) value is not (MailType.Notice or MailType.System)) {
                return null;
            }
            kind = (MailType) value;
        }
        int days = int.TryParse(value3?.Trim(), out int parsed) ? parsed : 0;
        if (target == "ReturnUser" && days <= 0) {
            return null;
        }
        return new SendMailEvent(target, contentId, kind, days);
    }

    // A ReturnUserYearRound row (KR 180001-180005): value1 the systemmailcontent id of the returner mail, value2 the
    // item, "id,count,rank,0" as a DailyLoginReward item (ServerTableMapper.ReadDailyLoginReward), value3 "<days
    // away>,<days before the next gift>". Chosen here: no client code reads the row (tableexporter only), and the
    // names are upstream's. The first field cannot be a level: the 2016 row (180001) has 60, above the KR level cap
    // of the time. A row without a mail, an item or days away is not stored; no second field is no wait.
    public static ReturnUserYearRound? YearRound(string? value1, string? value2, string? value3) {
        if (!int.TryParse(value1?.Trim(), out int contentId) || contentId <= 0) {
            return null;
        }
        string[] item = (value2 ?? string.Empty).Split(',', StringSplitOptions.TrimEntries);
        if (item.Length < 3 || !int.TryParse(item[0], out int itemId) || itemId <= 0
            || !int.TryParse(item[1], out int count) || count <= 0 || !short.TryParse(item[2], out short rank) || rank < 0) {
            return null;
        }
        string[] days = (value3 ?? string.Empty).Split(',', StringSplitOptions.TrimEntries);
        if (!int.TryParse(days[0], out int away) || away <= 0) {
            return null;
        }
        int wait = days.Length > 1 && int.TryParse(days[1], out int parsed) && parsed > 0 ? parsed : 0;
        return new ReturnUserYearRound(contentId, new RewardItem(itemId: itemId, rarity: rank, amount: count), away, wait);
    }

    // The systemmailcontent id a row mails, or 0 for a row that mails none.
    public static int ContentId(GameEventData? data) {
        return data switch {
            CharacterFirstConnectMail mail => mail.ContentId,
            SendMailEvent mail => mail.ContentId,
            ReturnUserYearRound gift => gift.MailId,
            _ => 0,
        };
    }

    // The ids the played client has a text for in the region: string/<language>/systemmailcontent<locale>.xml, every
    // language it ships. Null without a played client or without such a file.
    public static IReadOnlySet<int>? PlayedTexts(M2dReader? playedReader, string locale) {
        string name = $"/systemmailcontent{locale.ToLowerInvariant()}.xml";
        XmlDocument[] documents = playedReader?.Files
            .Where(file => file.Name.StartsWith("string/", StringComparison.OrdinalIgnoreCase) && file.Name.EndsWith(name, StringComparison.OrdinalIgnoreCase))
            .Select(playedReader.GetXmlDocument).ToArray() ?? [];
        return documents.Length == 0 ? null : TextIds(documents);
    }

    public static IReadOnlySet<int> TextIds(IEnumerable<XmlDocument> documents) {
        var ids = new HashSet<int>();
        foreach (XmlDocument document in documents) {
            foreach (XmlElement mail in document.GetElementsByTagName("mail").OfType<XmlElement>()) {
                if (int.TryParse(mail.GetAttribute("id"), NumberStyles.None, CultureInfo.InvariantCulture, out int id)) {
                    ids.Add(id);
                }
            }
        }
        return ids;
    }

    // Whether the played client can show the row's mail. Without the text it lists a mail with no sender and no
    // subject whose text is the bare number: the last global client has none for the Korean welcome and returner mails
    // (and no name for the returner item).
    public static bool HasText(GameEventData? data, IReadOnlySet<int>? texts) {
        int contentId = ContentId(data);
        return contentId == 0 || texts == null || texts.Contains(contentId);
    }
}
