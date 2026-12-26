using System.Linq;
using Maple2.Model.Enum;

namespace Maple2.Model.Game;

// The texts of system mails for the global client. A system or notice mail carries the id of a string/systemmailcontent
// row as its content, and the client takes the sender, title and text from its own table (CMailInfo::Read
// 0x1403e1690). The last global table (systemmailcontentna.xml, 208 rows) lacks ids the server's Korean tables and the
// wedding mails use: the client then shows no sender, no title and the bare number. Content that is not a number is
// shown as it is, so such a mail goes out with a text of the server's own.
public static class GlobalMailText {
    public const string Sender = "MapleStory 2 Team"; // the sender of the client's own rows

    // First and last id of each run of rows in the global client's table.
    private static readonly (int First, int Last)[] ClientRows = [
        (18051001, 18051001), (18051011, 18051015), (18071801, 18071801), (18071901, 18071904), (18082500, 18082500),
        (18100101, 18100105), (18101000, 18101000), (18101801, 18101807), (19101801, 19101806), (19111301, 19111310),
        (19121101, 19121103), (20011501, 20011507), (20021201, 20021205), (30000002, 30000002), (50000000, 50000010),
        (50002001, 50002001), (52000001, 52000002), (53000001, 53000092), (60000001, 60000001), (181108001, 181108002),
        (181206001, 181206002), (181219001, 181219001), (190110001, 190110003), (190112001, 190112004), (190207001, 190207001),
        (190228001, 190228005), (190328001, 190328006), (190403281, 190403281), (190411003, 190411003), (190412001, 190412001),
        (190425001, 190425002), (190530001, 190530003), (190627001, 190627004), (190725001, 190725004), (190919001, 190919004),
    ];

    // Whether the global client has a text for a system mail id.
    public static bool HasRow(int id) => ClientRows.Any(run => id >= run.First && id <= run.Last);

    // The sender, title and text a mail is written with to the global client: its own, unless it is a system or notice
    // mail the client has no text for. {0} and {1} are the mail's ContentArgs, put in by the client.
    public static (string Sender, string Title, string Content) Of(Mail mail) {
        // The new mentor's reward: its three text keys are not in the global client's stringcommon.xml, in any language.
        if (mail.Type is MailType.System && mail.Content.Contains(nameof(StringCode.s_mentoring_new_mentor_mail_content))) {
            return (Sender, "{0} is now your mentee", "You are now the mentor of {0}. The {1} mentor points for it are attached.");
        }
        if (mail.Type is not (MailType.System or MailType.Notice) || !mail.Content.All(char.IsAsciiDigit)) {
            return (mail.SenderName, mail.Title, mail.Content);
        }
        // The empty content is number 0 to the client: no row.
        int id = int.TryParse(mail.Content, out int value) ? value : 0;
        if (HasRow(id) || (mail.Content.Length == 0 && mail.Title.Length > 0)) {
            return (mail.SenderName, mail.Title, mail.Content);
        }

        (string title, string content) = id switch {
            40000001 => ("Divorce filed", "You have filed for divorce from {0}.\n\nThe cooling-off period ends on {1}."),
            40000002 => ("Divorce filed", "{0} has filed for divorce.\n\nThe cooling-off period ends on {1}."),
            40000003 => ("Divorce agreed", "Your partner has agreed to the divorce. The fee you paid is returned with this mail."),
            40000004 => ("Divorce agreed", "You have agreed to the divorce. You are no longer married."),
            40000005 => ("Divorce complete", "The cooling-off period is over. You are no longer married."),
            40000006 => ("Engagement ended", "Your engagement has ended because no wedding was held in time."),
            40000007 => ("Divorce cancelled", "{0} has cancelled the divorce. You are still married."),
            40000008 => ("Wedding hall reserved", "Your wedding hall is reserved. Please accept these gifts for your wedding."),
            40000010 => ("Congratulations on your wedding!", "Your wedding is complete. Please accept these gifts."),
            40000011 => ("Divorce complete", "You and your partner have agreed to divorce. You are no longer married."),
            40000013 => ("Wedding hall cancelled", "Your wedding hall reservation is cancelled. You can use the attached coupon for a new one."),
            _ when mail.Items.Count > 0 => ("An item has arrived!", "It is attached to this mail. You need a free slot in your bag to take it."),
            _ when mail.Meso > 0 || mail.Meret > 0 || mail.GameMeret > 0 => ("A payment has arrived!", "It is attached to this mail and is lost when the mail runs out."),
            _ => ("A message for you", "You have received a message from the server."),
        };
        return (mail.SenderName.Length > 0 ? mail.SenderName : Sender, title, content);
    }
}
