using Maple2.Model.Enum;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Mail = Maple2.Model.Game.Mail;
using Item = Maple2.Model.Game.Item;

namespace Maple2.Database.Storage;

public partial class GameStorage {
    public partial class Request {
        public Mail? GetMail(long mailId, long characterId) {
            Model.Mail? model = Context.Mail.Find(characterId, mailId);
            if (model == null) {
                return null;
            }

            Mail mail = model;
            foreach (Item item in GetAllItems(mailId)) {
                mail.Items.Add(item);
            }

            return mail;
        }

        public ICollection<Mail> GetSentMail(long characterId) {
            Mail[] mails = Context.Mail.Where(mail => mail.SenderId == characterId)
                .AsEnumerable()
                .Select<Model.Mail, Mail>(mail => mail)
                .ToArray();

            foreach (Mail mail in mails) {
                foreach (Item item in GetAllItems(mail.Id)) {
                    mail.Items.Add(item);
                }
            }

            return mails;
        }

        // Binds all mails from an account to the first character that access them
        public void BindAccountMailsToCharacter(long accountId, long characterId) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
            BeginTransaction();

            List<Model.Mail> mails = Context.Mail.Where(mail => mail.ReceiverId == accountId).ToList();
            if (mails.Count == 0) {
                Commit();
                return;
            }

            foreach (Model.Mail mail in mails) {
                Context.Mail.Remove(mail);
            }

            Context.SaveChanges();

            foreach (Model.Mail mail in mails) {
                mail.ReceiverId = characterId;
                Context.Mail.Add(mail);
            }

            Context.SaveChanges();

            if (!Commit()) {
                throw new Exception("Failed to bind account mails to character");
            }
        }

        // An unread mail the character still sees. An expired one is hidden by the client's mail list, so its owner can
        // neither read nor delete it, and it must not hold back the delete of the character or the account.
        public bool HasUnreadMail(long characterId, long now) {
            return Context.Mail.Where(mail => mail.ReceiverId == characterId)
                .AsEnumerable()
                .Select<Model.Mail, Mail>(mail => mail)
                .Any(mail => mail.ReadTime == 0 && !mail.IsExpired(now));
        }

        // The mails with an id above minId, without those in known: their items are not read again.
        public ICollection<Mail> GetAllMail(long characterId, long minId = 0, ICollection<long>? known = null) {
            Mail[] mails = Context.Mail.Where(mail => mail.ReceiverId == characterId)
                .Where(mail => mail.Id > minId)
                .AsEnumerable()
                .Where(mail => known == null || !known.Contains(mail.Id))
                .Select<Model.Mail, Mail>(mail => mail)
                .ToArray();

            foreach (Mail mail in mails) {
                foreach (Item item in GetAllItems(mail.Id)) {
                    mail.Items.Add(item);
                }
            }

            return mails;
        }

        public Mail? CreateMail(Mail mail) {
            mail.SetDefaultExpiry(game.serverTableMetadata.ConstantsTable.MailExpiryDays, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            Model.Mail model = mail;
            model.Id = 0;
            if (mail.Items.Count == 0) {
                Context.Mail.Add(model);
                return SaveChanges() ? model : null;
            }

            BeginTransaction();
            Context.Mail.Add(model);
            if (!SaveChanges()) {
                Rollback();
                return null;
            }

            // The items move to the mail in the same transaction: a mail whose items were not saved is not sent.
            if (!SaveItems(model.Id, mail.Items.ToArray())) {
                Rollback();
                return null;
            }
            if (!Commit()) {
                return null;
            }

            Mail updatedMail = model;
            foreach (Item item in mail.Items) {
                updatedMail.Items.Add(item);
            }

            return updatedMail;
        }

        public Mail? MarkMailRead(long mailId, long characterId) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.Mail? mail = Context.Mail.Find(characterId, mailId);
            if (mail == null || mail.ReadTime > DateTime.Now) {
                return null;
            }

            mail.ReadTime = DateTime.Now;
            Context.Mail.Update(mail);
            return SaveChanges() ? mail : null;
        }

        public bool DeleteMail(long mailId, long characterId) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.Mail? mail = Context.Mail.Find(characterId, mailId);
            if (mail == null) {
                return false;
            }

            Context.Mail.Remove(mail);
            // Uncollected items go with the mail: their rows lose the owner, and the World's sweep of unowned rows deletes
            // them a week later. That week starts with a row that has no time; the one it was made at would be long over.
            // Fitting doll rows are keyed by a cube uid that can equal the mail id and stay.
            var written = new List<long>();
            foreach (Model.Item item in Context.Item.Where(item => item.OwnerId == mailId && item.Group != ItemGroup.FittingDoll)) {
                item.OwnerId = 0;
                item.LastModified = default;
                written.Add(item.Id);
            }
            return WriteForgetting(written.ToArray(), SaveChanges);
        }

        public Mail? UpdateMail(Mail mail) {
            Model.Mail model = mail;
            // MarkMailRead in the same request leaves its row tracked (collecting an unread mail reads it first);
            // a second instance with the same key cannot be attached beside it.
            Model.Mail? tracked = Context.Mail.Local.FirstOrDefault(row => row.Id == model.Id && row.ReceiverId == model.ReceiverId);
            if (tracked != null) {
                Context.Entry(tracked).State = EntityState.Detached;
            }
            Context.Mail.Update(model);
            return SaveChanges() ? model : null;
        }

        // Writes a collect of mail's mesos and merets: only while the stored collect times are still the ones the
        // collect read (`read`, before it set them), so of two collects of one mail (two game servers holding the
        // player) one marks it collected and the other changes nothing and gets false. On a relational DB the stored
        // row is locked for the test and the write; the in-memory store (the tests) has no row lock to take.
        public bool CollectMail(Mail mail, (long Meso, long Meret, long GameMeret) read) {
            try {
                // Inside a request's transaction (a purchase save storing the collected currency with it) the test and
                // the write are part of that transaction, which commits or rolls back both.
                using IDbContextTransaction? transaction = Context.Database.CurrentTransaction == null ? Context.Database.BeginTransaction() : null;
                if (Context.Database.IsRelational()) {
                    Context.Database.ExecuteSqlRaw("SELECT `Id` FROM `mail` WHERE `ReceiverId` = {0} AND `Id` = {1} FOR UPDATE",
                        mail.ReceiverId, mail.Id);
                }
                Model.MailCurrency? stored = Context.Mail.AsNoTracking()
                    .Where(row => row.ReceiverId == mail.ReceiverId && row.Id == mail.Id)
                    .Select(row => row.Currency)
                    .FirstOrDefault();
                if (stored == null || (stored.MesoCollectTime, stored.MeretCollectTime, stored.GameMeretCollectTime) != read) {
                    return false;
                }
                if (UpdateMail(mail) == null) {
                    return false; // the transaction is rolled back when it is disposed
                }

                transaction?.Commit();
                return true;
            } catch (Exception ex) {
                Logger.LogError(ex, "Failed to collect mail {MailId}", mail.Id);
                Context.ChangeTracker.Clear();
                return false;
            }
        }
    }
}
