using System.Security.Cryptography;
using Maple2.Database.Context;
using Maple2.Database.Extensions;
using Maple2.Model.Enum;
using Maple2.Model.Validators;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using UgcResource = Maple2.Model.Game.UgcResource;

namespace Maple2.Database.Storage;

public partial class WebStorage {
    private readonly ILogger logger;
    private readonly DbContextOptions options;

    public WebStorage(DbContextOptions options, ILogger<WebStorage> logger) {
        this.options = options;
        this.logger = logger;
    }

    public Request Context() {
        // We use NoTracking by default since most requests are Read or Overwrite.
        // If we need tracking for modifying data, we can set it individually as needed.
        var context = new WebContext(options);
        context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;

        return new Request(context, logger);
    }

    public partial class Request(WebContext context, ILogger logger) : DatabaseRequest<WebContext>(context, logger) {

        // uploadUntil opens the resource's upload (the web server takes its files until then, once each); targetId is the
        // folder its files go under (the design's item, the banner, the guild).
        // The id is random, so that an upload stays tied to the character it was opened for. The client keeps it as an
        // __int64 and sends it back as it got it (CUgcManager::OnUploadAccepted, ugcmanager_4.cpp:3555;
        // CSoapClient::UploadUgcFile, soapclient.cpp:302).
        public UgcResource? CreateUgc(UgcType type, long ownerId, long targetId = 0, DateTime? uploadUntil = null) {
            long id;
            do {
                id = NewUgcId();
            } while (Context.UgcResource.Any(ugc => ugc.Id == id));
            var model = new Model.UgcResource {
                Id = id,
                Type = type,
                OwnerId = ownerId,
                TargetId = targetId,
                UploadUntil = uploadUntil,
                UploadedParts = uploadUntil == null ? (byte) 0 : UgcRules.UploadUnconfirmed,
            };
            Context.UgcResource.Add(model);

            return Context.TrySaveChanges() ? model : null;
        }

        // A positive 63-bit id from the system's cryptographic generator; 0 is "no resource" everywhere.
        public static long NewUgcId() {
            while (true) {
                long id = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(sizeof(long))) & long.MaxValue;
                if (id != 0) {
                    return id;
                }
            }
        }

        public bool SaveUgc(UgcResource ugc, long ownerId) {
            Model.UgcResource model = ugc;
            model.OwnerId = ownerId;
            Context.UgcResource.Update(model);

            return SaveChanges();
        }

        public bool UpdatePath(long id, string path) {
            Model.UgcResource? model = Context.UgcResource.Find(id);
            if (model == null) {
                return false;
            }

            model.Path = path;
            Context.UgcResource.Update(model);
            return SaveChanges();
        }

        public UgcResource? GetUgc(long id) {
            return Context.UgcResource.Find(id);
        }

        // Takes one file of an open upload: the resource's upload is still open at now and the part not taken yet. A
        // taken part is never taken again, so nothing replaces it; the window stays, so a retry of the same file inside
        // it can be answered with the stored one (WebController). The save checks the row's LastModified, so of two
        // requests that read the same row only one takes the part. The path of a file that has one (path) is written by the
        // same save, so a taken part never stands without its path; a save that fails takes nothing.
        public bool TakeUpload(long id, byte part, DateTime now, string? path = null) {
            Model.UgcResource? model = Context.UgcResource.Find(id);
            if (model?.UploadUntil == null || now > model.UploadUntil.Value || (model.UploadedParts & part) != 0) {
                return false;
            }

            model.UploadedParts |= part;
            if (path != null) {
                model.Path = path;
            }
            Context.UgcResource.Update(model);
            return Context.TrySaveChanges();
        }

        // Undoes a TakeUpload whose file was not put in place: the part is free again for the client's next try, and the
        // path of the resource's file is empty again (the icon's take wrote none).
        public bool GiveBackUpload(long id, byte part) {
            Model.UgcResource? model = Context.UgcResource.Find(id);
            if (model == null || (model.UploadedParts & part) == 0) {
                return false;
            }

            model.UploadedParts = (byte) (model.UploadedParts & ~part);
            if ((part & UgcRules.UploadFile) != 0) {
                model.Path = string.Empty;
            }
            Context.UgcResource.Update(model);
            return Context.TrySaveChanges();
        }

        // The upload's files are about to be named by something stored (keep), or were not after all: only an upload
        // that is not kept is deleted (DeleteUpload). False when the upload is gone, or the row could not be written.
        public bool KeepUpload(long id, bool keep = true) {
            // Again when the row changed in between: a repeated file's take, or the web server's delete.
            for (int i = 0; i < 5; i++) {
                Model.UgcResource? model = Context.UgcResource.Find(id);
                if (model == null) {
                    return false;
                }
                byte parts = (byte) (keep ? model.UploadedParts & ~UgcRules.UploadUnconfirmed : model.UploadedParts | UgcRules.UploadUnconfirmed);
                if (parts == model.UploadedParts || model.UploadUntil == null) {
                    return true;
                }
                model.UploadedParts = parts;
                Context.UgcResource.Update(model);
                bool saved = Context.TrySaveChanges(out DbUpdateConcurrencyException? conflict);
                Context.ChangeTracker.Clear();
                if (saved || conflict == null) {
                    return saved;
                }
            }
            return false;
        }

        // Uploads never confirmed whose window ended before the time, in the order of their ids.
        public List<UgcResource> UnconfirmedUploads(DateTime endedBefore, long afterId, int count) {
            return Context.UgcResource
                .Where(ugc => ugc.Id > afterId && ugc.UploadUntil < endedBefore && (ugc.UploadedParts & UgcRules.UploadUnconfirmed) != 0)
                .OrderBy(ugc => ugc.Id).Take(count).AsEnumerable().Select(ugc => (UgcResource) ugc).ToList();
        }

        // The characters' uploads that have a file and are not confirmed, the oldest first.
        public List<UgcResource> UnconfirmedUploads(ICollection<long> ownerIds) {
            const byte files = UgcRules.UploadFile | UgcRules.UploadIcon;
            return Context.UgcResource
                .Where(ugc => ownerIds.Contains(ugc.OwnerId) && ugc.UploadUntil != null
                    && (ugc.UploadedParts & UgcRules.UploadUnconfirmed) != 0 && (ugc.UploadedParts & files) != 0)
                .OrderBy(ugc => ugc.UploadUntil).AsEnumerable().Select(ugc => (UgcResource) ugc).ToList();
        }

        // Deletes an upload that is not confirmed. The row goes first and stays locked until the files are gone, so a
        // confirmation either keeps the upload before (KeepUpload; nothing is deleted then) or finds it gone. A file that
        // stays keeps the row, for the next try.
        public bool DeleteUpload(long id, Func<UgcResource, bool> deleteFiles) {
            Model.UgcResource? model = Context.UgcResource.Find(id);
            if (model == null || (model.UploadedParts & UgcRules.UploadUnconfirmed) == 0) {
                return false;
            }
            BeginTransaction();
            Context.UgcResource.Remove(model);
            bool deleted = Context.TrySaveChanges(out _);
            Context.ChangeTracker.Clear();
            return deleted && deleteFiles(model) && Commit();
        }
    }
}
