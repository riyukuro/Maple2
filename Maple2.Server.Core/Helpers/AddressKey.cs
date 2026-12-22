using System;
using System.Net;
using System.Net.Sockets;

namespace Maple2.Server.Core.Helpers;

// The key a limit per client address counts by. An IPv4 address counts as itself, also when it comes in as an IPv6
// one. An IPv6 address counts by its /56: that is the usual prefix a provider gives one home, and every /64 inside it
// is the same customer, so a /64 key would give one home 256 counts. A /48 holder still gets 256 counts.
public static class AddressKey {
    public static string Of(IPAddress? address) {
        if (address == null) {
            return "";
        }
        if (address.IsIPv4MappedToIPv6) {
            return address.MapToIPv4().ToString();
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6) {
            byte[] bytes = address.GetAddressBytes();
            Array.Clear(bytes, 7, 9);
            return new IPAddress(bytes) + "/56";
        }
        return address.ToString();
    }

    // From an address as text; a text that is no address is its own key.
    public static string Of(string address) => IPAddress.TryParse(address, out IPAddress? parsed) ? Of(parsed) : address;
}
