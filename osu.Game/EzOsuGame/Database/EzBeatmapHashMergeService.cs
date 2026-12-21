// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Game.Beatmaps;
using osu.Game.Database;
using osu.Game.Scoring;
using Realms;

namespace osu.Game.EzOsuGame.Database
{
    public enum EzBeatmapHashMergePhase
    {
        BackingUp,
        Merging,
    }

    /// <summary>
    /// Merges beatmaps sharing the same content hash across different beatmap sets into the highest-priority set.
    /// Scores matching a merged hash are reattached to the surviving beatmap; sets left empty are removed.
    /// </summary>
    public sealed class EzBeatmapHashMergeService
    {
        public const string BACKUP_DIRECTORY_NAME = "backups";

        private readonly RealmAccess realm;
        private readonly Storage storage;
        private readonly IWorkingBeatmapCache? workingBeatmapCache;

        public EzBeatmapHashMergeService(RealmAccess realm, Storage storage, IWorkingBeatmapCache? workingBeatmapCache = null)
        {
            this.realm = realm;
            this.storage = storage;
            this.workingBeatmapCache = workingBeatmapCache;
        }

        /// <summary>
        /// Priority used to choose the surviving set when duplicate hashes have differing online statuses.
        /// Ranked &gt; Approved &gt; Qualified &gt; Loved &gt; Pending &gt; WIP &gt; Graveyard &gt; local (None / LocallyModified).
        /// </summary>
        public static int GetStatusPriority(BeatmapOnlineStatus status) => status switch
        {
            BeatmapOnlineStatus.Ranked => 7,
            BeatmapOnlineStatus.Approved => 6,
            BeatmapOnlineStatus.Qualified => 5,
            BeatmapOnlineStatus.Loved => 4,
            BeatmapOnlineStatus.Pending => 3,
            BeatmapOnlineStatus.WIP => 2,
            BeatmapOnlineStatus.Graveyard => 1,
            _ => 0,
        };

        /// <summary>
        /// Creates a full backup of the Realm database under the data directory's backups/ folder.
        /// Uses <see cref="Realm.WriteCopy"/> so it can run while other Realm operations continue.
        /// </summary>
        public string CreateBackup()
        {
            string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
            string extension = Path.GetExtension(realm.Filename);
            string baseName = Path.GetFileNameWithoutExtension(realm.Filename);
            string relativePath = $"{BACKUP_DIRECTORY_NAME}/{baseName}_{timestamp}{extension}";
            string fullPath = storage.GetFullPath(relativePath);
            int suffix = 1;

            while (File.Exists(fullPath))
            {
                relativePath = $"{BACKUP_DIRECTORY_NAME}/{baseName}_{timestamp}_{suffix}{extension}";
                fullPath = storage.GetFullPath(relativePath);
                suffix++;
            }

            string? parent = Path.GetDirectoryName(fullPath);

            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            Logger.Log($"Creating full realm database backup at {relativePath}", LoggingTarget.Database);

            realm.Run(r =>
            {
                var destinationConfig = new RealmConfiguration(fullPath)
                {
                    SchemaVersion = r.Config.SchemaVersion,
                };

                r.WriteCopy(destinationConfig);
            });

            if (!File.Exists(fullPath) || new FileInfo(fullPath).Length == 0)
                throw new IOException($"Realm backup was not created at {fullPath}.");

            return relativePath;
        }

        /// <summary>
        /// Backs up the Realm database first, then merges duplicate-hash beatmaps and scores.
        /// </summary>
        public EzBeatmapHashMergeResult BackUpAndMerge()
        {
            string backupPath = CreateBackup();
            EzBeatmapHashMergeResult result = Merge();
            result.BackupPath = backupPath;
            return result;
        }

        /// <summary>
        /// Runs backup and merge on a background thread. Callers must call <see cref="InvalidateCaches"/> on the
        /// update thread once the returned task completes.
        /// </summary>
        public Task<EzBeatmapHashMergeResult> BackUpAndMergeAsync(IProgress<EzBeatmapHashMergePhase>? progress = null, CancellationToken cancellationToken = default)
        {
            return Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(EzBeatmapHashMergePhase.BackingUp);

                string backupPath = CreateBackup();
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(EzBeatmapHashMergePhase.Merging);

                var invalidatedBeatmaps = new List<BeatmapInfo>();
                EzBeatmapHashMergeResult result = realm.Write(r => merge(r, invalidatedBeatmaps));
                result.BackupPath = backupPath;
                result.InvalidatedBeatmaps = invalidatedBeatmaps;
                return result;
            }, cancellationToken);
        }

        /// <summary>
        /// Merges duplicate-hash beatmaps across beatmap sets without creating a backup.
        /// </summary>
        public EzBeatmapHashMergeResult Merge()
        {
            var invalidatedBeatmaps = new List<BeatmapInfo>();
            EzBeatmapHashMergeResult result = realm.Write(r => merge(r, invalidatedBeatmaps));
            result.InvalidatedBeatmaps = invalidatedBeatmaps;
            InvalidateCaches(result);
            return result;
        }

        public void InvalidateCaches(EzBeatmapHashMergeResult result)
        {
            foreach (var beatmap in result.InvalidatedBeatmaps)
                workingBeatmapCache?.Invalidate(beatmap);

            result.InvalidatedBeatmaps.Clear();
        }

        private static EzBeatmapHashMergeResult merge(Realm r, List<BeatmapInfo> invalidatedBeatmaps)
        {
            var result = new EzBeatmapHashMergeResult();
            var affectedSetIds = new HashSet<Guid>();

            var groups = r.All<BeatmapSetInfo>()
                         .Where(s => !s.DeletePending && !s.Protected)
                         .AsEnumerable()
                         .SelectMany(s => s.Beatmaps
                                           .Where(b => !string.IsNullOrEmpty(b.Hash))
                                           .Select(b => new BeatmapEntry(s, b)))
                         .GroupBy(e => e.Beatmap.Hash, StringComparer.Ordinal)
                         .Where(g => g.Select(e => e.Set.ID).Distinct().Count() > 1)
                         .ToList();

            foreach (var group in groups)
            {
                string hash = group.Key;
                List<BeatmapEntry> entries = group.ToList();
                List<BeatmapSetInfo> sets = entries.Select(e => e.Set).DistinctBy(s => s.ID).ToList();

                BeatmapSetInfo targetSet = sets
                                           .OrderByDescending(s => GetStatusPriority(s.Status))
                                           .ThenBy(s => s.DateAdded)
                                           .ThenBy(s => s.ID.ToString(), StringComparer.Ordinal)
                                           .First();

                BeatmapInfo survivor = entries
                                       .Where(e => e.Set.ID == targetSet.ID)
                                       .Select(e => e.Beatmap)
                                       .OrderByDescending(b => b.OnlineID > 0)
                                       .ThenBy(b => b.ID.ToString(), StringComparer.Ordinal)
                                       .First();

                List<BeatmapEntry> duplicateEntries = entries.Where(e => e.Beatmap.ID != survivor.ID).ToList();
                HashSet<Guid> duplicateIds = duplicateEntries.Select(e => e.Beatmap.ID).ToHashSet();

                foreach (var entry in entries)
                {
                    invalidatedBeatmaps.Add(entry.Beatmap.Detach());
                    affectedSetIds.Add(entry.Set.ID);
                }

                // Reattach scores before deleting duplicate beatmaps so none end up orphaned.
                foreach (var score in r.All<ScoreInfo>().Where(s => s.BeatmapHash == hash).AsEnumerable().ToList())
                {
                    if (score.BeatmapInfo == null || duplicateIds.Contains(score.BeatmapInfo.ID))
                    {
                        score.BeatmapInfo = survivor;
                        result.ReassignedScores++;
                    }
                }

                foreach (var entry in duplicateEntries)
                {
                    BeatmapInfo duplicate = entry.Beatmap;
                    BeatmapSetInfo set = entry.Set;

                    set.Beatmaps.Remove(duplicate);

                    bool hashStillUsedInSet = set.Beatmaps.Any(b => string.Equals(b.Hash, hash, StringComparison.Ordinal));

                    if (!hashStillUsedInSet)
                    {
                        foreach (var usage in set.Files.Where(f => string.Equals(f.File.Hash, hash, StringComparison.Ordinal)).ToList())
                            set.Files.Remove(usage);
                    }

                    r.Remove(duplicate.Metadata);
                    r.Remove(duplicate);
                    result.RemovedBeatmaps++;
                }

                result.MergedHashGroups++;
            }

            foreach (Guid setId in affectedSetIds)
            {
                BeatmapSetInfo? set = r.Find<BeatmapSetInfo>(setId);

                if (set == null || set.Protected || set.DeletePending)
                    continue;

                if (set.Beatmaps.Any())
                    continue;

                r.Remove(set);
                result.RemovedBeatmapSets++;
            }

            return result;
        }

        private readonly record struct BeatmapEntry(BeatmapSetInfo Set, BeatmapInfo Beatmap);
    }

    public sealed class EzBeatmapHashMergeResult
    {
        /// <summary>
        /// Backup path relative to the data directory, populated by <see cref="EzBeatmapHashMergeService.BackUpAndMerge"/>.
        /// </summary>
        public string BackupPath { get; internal set; } = string.Empty;

        public int MergedHashGroups { get; internal set; }

        public int RemovedBeatmaps { get; internal set; }

        public int RemovedBeatmapSets { get; internal set; }

        public int ReassignedScores { get; internal set; }

        internal List<BeatmapInfo> InvalidatedBeatmaps { get; set; } = new List<BeatmapInfo>();
    }
}
