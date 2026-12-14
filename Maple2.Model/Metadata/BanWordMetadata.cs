namespace Maple2.Model.Metadata;

// Which client string table a banned word came from. The client keeps one table per kind and checks them by the mask a
// text field passes (CBanTextChecker::CheckTextOption), so the kind decides how the word matches: inside a text, as a
// whole space-separated word, at the start of a word, or as the whole text.
public enum BanWordKind : byte {
    // banword: refused anywhere inside a text.
    BanWord = 0,
    // banwordall: refused only as a whole space-separated word ("tit" is refused, "title" is not).
    BanWordAll = 1,
    // ugcbanword: the extra words for item names and market texts.
    Ugc = 2,
    // startwithword: refused when a word of the text starts with it.
    StartWith = 3,
    // reserveword: refused anywhere inside a text.
    ReserveWord = 4,
    // reserveidall: refused as the whole text (a character name that is a reserved name).
    ReserveIdAll = 5,
    // reserveidany: refused anywhere inside a character name or search text.
    ReserveIdAny = 6,
}

public record BanWordMetadata(long Id, string Value, BanWordKind Kind = BanWordKind.BanWord) {
    public bool Ugc => Kind == BanWordKind.Ugc;
}
