using Maple2.Model.Error;
using Maple2.Tools;

namespace Maple2.Server.Core.Constants;

// Error codes that are another number for the global client. The enums hold the Korean client's; a code is changed where
// its packet is written. The other codes the server sends (fishing, party search, moves, room timers, texts) are the same
// in both clients.
public static class ClientCodes {
    public static int Of(ShopError error) => ClientVersion.IsGms2 ? Gms2(error) : (int) error;
    public static int Of(BeautyError error) => ClientVersion.IsGms2 ? Gms2(error) : (int) error;
    // A MeretMarketError or a purchase error.
    public static int OfMeretMarket(int error) => ClientVersion.IsGms2 ? Gms2MeretMarket(error) : error;

    // The Korean client's switch has one code more, 7 (the item is not there). The nearest text of the global client is
    // that of 4 (its uishopdialog.cpp, Shop mode 15).
    public static int Gms2(ShopError error) => error switch {
        < ShopError.s_err_invalid_item => (int) error,
        ShopError.s_err_invalid_item => 4,
        _ => (int) error - 1,
    };

    // One code more from 7 on as well; the last one, with the code in its text, is the same.
    public static int Gms2(BeautyError error) => error switch {
        < (BeautyError) 7 or BeautyError.s_beauty_msg_error_code => (int) error,
        _ => (int) error - 1,
    };

    // The Korean client has one code more from 0x8C on and three more from 0xA1 on. Those four get the common text.
    public static int Gms2MeretMarket(int error) => error switch {
        < 0x8C => error,
        0x8C or 0xA1 or 0xA2 or 0xA3 => 0x68,
        < 0xA1 => error - 1,
        _ => error - 4,
    };
}
