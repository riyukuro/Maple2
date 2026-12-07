using Maple2.Model.Game.Party;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;

namespace Maple2.Server.World.Containers;

public class PartySearchManager : IDisposable {
    public required ChannelClientLookup ChannelClients { get; init; }
    public readonly PartySearch PartySearch;
    public readonly Party Party;

    public PartySearchManager(PartySearch partySearch, Party party) {
        PartySearch = partySearch;
        Party = party;
    }

    // The listing leaves the party at once; the members are told once (Remove sent it twice, then Dispose).
    public void Dispose() {
        if (ReferenceEquals(Party.Search, PartySearch)) {
            Party.Search = null;
        }
        Broadcast(new PartySearchRequest() {
            Remove = new PartySearchRequest.Types.Remove(),
            Id = PartySearch.Id,
        });
    }

    public void Set(long requestorId) {
        Broadcast(new PartySearchRequest {
            Set = new PartySearchRequest.Types.Set {
                PartySearch = new PartySearchInfo {
                    Id = PartySearch.Id,
                    PartyId = PartySearch.PartyId,
                    CreationTime = PartySearch.CreationTime,
                    LeaderAccountId = PartySearch.LeaderAccountId,
                    LeaderCharacterId = PartySearch.LeaderCharacterId,
                    LeaderName = PartySearch.LeaderName,
                    MemberCount = PartySearch.MemberCount,
                    Name = PartySearch.Name,
                    NoApproval = PartySearch.NoApproval,
                    Size = PartySearch.Size,
                },
                RequestorId = requestorId,
            },
        });
    }

    public void Remove() => Dispose();

    // In a party step the channel calls are made after the lock is released (PartyLookup.Defer); outside one, now.
    public void Broadcast(PartySearchRequest request) {
        if (request.Id > 0 && request.Id != PartySearch.Id) {
            throw new InvalidOperationException($"Broadcasting {request.PartySearchCase} for incorrect party search: {request.Id} => {PartySearch.Id}");
        }

        request.PartyId = Party.Id;
        request.Id = PartySearch.Id;
        // The members now, under the lock, as PartyManager.SendTo takes them: a later change in the step does not
        // change who hears this one.
        (short Channel, long[] Ids)[] targets = Party.Members.Values
            .GroupBy(member => member.Info.Channel)
            .Select(group => (group.Key, group.Select(member => member.Info.CharacterId).ToArray()))
            .ToArray();
        PartyLookup.Defer(() => {
            foreach ((short channel, long[] ids) in targets) {
                if (!ChannelClients.TryGetClient(channel, out ChannelClient? client)) {
                    continue;
                }

                request.ReceiverIds.Clear();
                request.ReceiverIds.AddRange(ids);

                try {
                    client.PartySearch(request);
                } catch { }
            }
        });
    }

}
