using BannerSlot = Maple2.Model.Game.Ugc.BannerSlot;

namespace Maple2.Database.Storage;

public partial class GameStorage {
    public partial class Request {
        public List<BannerSlot> FindBannerSlotsByBannerId(long bannerId) {
            TimeZoneInfo zone = TimeZoneInfo.Local;   // the slot's date and hour are the server's
            return Context.BannerSlots
                .Where(slot => slot.BannerId == bannerId)
                .Select(slot => new BannerSlot(slot.Id, slot.ActivateTime, slot.BannerId, slot.Template, zone))
                .ToList();
        }

        public BannerSlot AddBannerSlot(BannerSlot slot) {
            Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<Model.BannerSlot> result = Context.BannerSlots.Add(new Model.BannerSlot {
                ActivateTime = slot.ActivateTime,
                BannerId = slot.BannerId,
                Template = slot.Template,
            });

            Context.SaveChanges();

            slot.Id = result.Entity.Id;

            return slot;
        }

        // The new slots of one reservation, in one SaveChanges: all rows are written or none.
        public void AddBannerSlots(List<BannerSlot> slots) {
            var rows = slots.Select(slot => new Model.BannerSlot {
                ActivateTime = slot.ActivateTime,
                BannerId = slot.BannerId,
                Template = slot.Template,
            }).ToList();
            Context.BannerSlots.AddRange(rows);

            Context.SaveChanges();

            for (int i = 0; i < slots.Count; i++) {
                slots[i].Id = rows[i].Id;
            }
        }

        public void UpdateBannerSlot(BannerSlot slot) {
            Context.BannerSlots.Update(slot);

            Context.SaveChanges();
        }

        public void RemoveBannerSlots(IEnumerable<BannerSlot> slots) {
            foreach (BannerSlot slot in slots) {
                Context.BannerSlots.Remove(slot);
            }

            Context.SaveChanges();
        }
    }
}
