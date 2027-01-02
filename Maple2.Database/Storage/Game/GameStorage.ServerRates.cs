using Maple2.Database.Model;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Database.Storage;

public partial class GameStorage {
    public partial class Request {
        private const string RATES = "Rates-";

        // The rates of the server, as the World wrote them into the one server-info row that has them; null without one.
        public string? GetServerRates() {
            string? key = Context.ServerInfo.AsNoTracking()
                .Where(row => row.Key.StartsWith(RATES))
                .OrderByDescending(row => row.LastModified)
                .Select(row => row.Key)
                .FirstOrDefault();
            return key?[RATES.Length..];
        }

        // Replaces the row; null leaves none.
        public void StoreServerRates(string? rates) {
            ServerInfo[] rows = Context.ServerInfo.Where(row => row.Key.StartsWith(RATES)).ToArray();
            string? key = rates == null ? null : RATES + rates;
            Context.ServerInfo.RemoveRange(rows.Where(row => row.Key != key));
            if (key != null && rows.All(row => row.Key != key)) {
                Context.ServerInfo.Add(new ServerInfo { Key = key, LastModified = DateTime.UtcNow });
            }
            Context.SaveChanges();
        }
    }
}
