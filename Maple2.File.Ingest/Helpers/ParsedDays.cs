using ParserDay = Maple2.File.Parser.Enum.DayOfWeek;

namespace Maple2.File.Ingest.Helpers;

// The days of a dayOfWeek attribute (1 Sunday to 7 Saturday). The parser reads a number outside that as unknown.
public static class ParsedDays {
    // The days that were read. An unknown one is left out and logged (it was taken as a Sunday). Chosen here: a row
    // that names days, none of them known, keeps Sunday, as no day at all would mean every day.
    public static ParserDay[] Read(ParserDay[] days, string row) {
        ParserDay[] known = days.Where(day => day != ParserDay.unknown).ToArray();
        if (known.Length == days.Length) {
            return days;
        }
        Console.WriteLine($"{row}: {days.Length - known.Length} of {days.Length} days unknown, {(known.Length == 0 ? "taken as Sunday" : "left out")}");
        return known.Length == 0 ? [ParserDay.sun] : known;
    }

    public static System.DayOfWeek Of(ParserDay day) => (System.DayOfWeek) ((int) day - 1);
}
