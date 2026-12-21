// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using osu.Game.Beatmaps;
using osu.Game.Database;
using osu.Game.EzOsuGame.Database;
using osu.Game.Models;
using osu.Game.Rulesets;
using osu.Game.Scoring;
using osu.Game.Tests.Database;
using Realms;

namespace osu.Game.Tests.EzOsuGame.Database
{
    [TestFixture]
    public class EzBeatmapHashMergeServiceTest : RealmTest
    {
        private const string shared_hash = "hash-shared";
        private const string unique_hash = "hash-unique";

        [Test]
        public void Status_priority_order_is_ranked_approved_qualified_loved_pending_wip_graveyard_local()
        {
            Assert.That(EzBeatmapHashMergeService.GetStatusPriority(BeatmapOnlineStatus.Ranked), Is.GreaterThan(get(BeatmapOnlineStatus.Approved)));
            Assert.That(EzBeatmapHashMergeService.GetStatusPriority(BeatmapOnlineStatus.Approved), Is.GreaterThan(get(BeatmapOnlineStatus.Qualified)));
            Assert.That(EzBeatmapHashMergeService.GetStatusPriority(BeatmapOnlineStatus.Qualified), Is.GreaterThan(get(BeatmapOnlineStatus.Loved)));
            Assert.That(EzBeatmapHashMergeService.GetStatusPriority(BeatmapOnlineStatus.Loved), Is.GreaterThan(get(BeatmapOnlineStatus.Pending)));
            Assert.That(EzBeatmapHashMergeService.GetStatusPriority(BeatmapOnlineStatus.Pending), Is.GreaterThan(get(BeatmapOnlineStatus.WIP)));
            Assert.That(EzBeatmapHashMergeService.GetStatusPriority(BeatmapOnlineStatus.WIP), Is.GreaterThan(get(BeatmapOnlineStatus.Graveyard)));
            Assert.That(EzBeatmapHashMergeService.GetStatusPriority(BeatmapOnlineStatus.Graveyard), Is.GreaterThan(get(BeatmapOnlineStatus.None)));
            Assert.That(EzBeatmapHashMergeService.GetStatusPriority(BeatmapOnlineStatus.None), Is.EqualTo(get(BeatmapOnlineStatus.LocallyModified)));

            static int get(BeatmapOnlineStatus status) => EzBeatmapHashMergeService.GetStatusPriority(status);
        }

        [Test]
        public void Merges_into_highest_priority_set_reassigns_scores_and_backs_up_realm()
        {
            RunTestWithRealm((realm, storage) =>
            {
                SeededSet localSet = null!;
                SeededSet graveyardSet = null!;
                SeededSet rankedSet = null!;
                Guid scoreOnLocal = default;
                Guid scoreOnGraveyard = default;
                Guid scoreOnRanked = default;
                Guid orphanScore = default;
                Guid scoreOnUnique = default;
                Guid unrelatedScore = default;

                realm.Write(r =>
                {
                    var ruleset = addRuleset(r);
                    DateTimeOffset baseDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

                    localSet = seedSet(r, ruleset, BeatmapOnlineStatus.None, baseDate.AddDays(-3), shared_hash);
                    graveyardSet = seedSet(r, ruleset, BeatmapOnlineStatus.Graveyard, baseDate.AddDays(-2), shared_hash);
                    rankedSet = seedSet(r, ruleset, BeatmapOnlineStatus.Ranked, baseDate, shared_hash, unique_hash);

                    scoreOnLocal = seedScore(r, ruleset, localSet.Beatmaps[shared_hash], shared_hash);
                    scoreOnGraveyard = seedScore(r, ruleset, graveyardSet.Beatmaps[shared_hash], shared_hash);
                    scoreOnRanked = seedScore(r, ruleset, rankedSet.Beatmaps[shared_hash], shared_hash);
                    orphanScore = seedScore(r, ruleset, null, shared_hash);
                    scoreOnUnique = seedScore(r, ruleset, rankedSet.Beatmaps[unique_hash], unique_hash);
                    unrelatedScore = seedScore(r, ruleset, null, "hash-elsewhere");
                });

                var service = new EzBeatmapHashMergeService(realm, storage);
                EzBeatmapHashMergeResult result = service.BackUpAndMerge();

                Assert.That(result.BackupPath, Does.StartWith(EzBeatmapHashMergeService.BACKUP_DIRECTORY_NAME + "/"));
                Assert.That(result.BackupPath, Does.EndWith(".realm"));
                Assert.That(storage.Exists(result.BackupPath), Is.True);

                using (var stream = storage.GetStream(result.BackupPath))
                    Assert.That(stream, Is.Not.Null);
                using (var stream = storage.GetStream(result.BackupPath))
                    Assert.That(stream!.Length, Is.GreaterThan(0));

                var backupConfig = new RealmConfiguration(storage.GetFullPath(result.BackupPath))
                {
                    SchemaVersion = (ulong)RealmAccess.EzFileSchemaVersion,
                    IsReadOnly = true,
                };

                using (var backup = Realm.GetInstance(backupConfig))
                {
                    Assert.That(backup.All<BeatmapSetInfo>().Count(), Is.EqualTo(3));
                    Assert.That(backup.All<BeatmapInfo>().Count(b => b.Hash == shared_hash), Is.EqualTo(3));
                    Assert.That(backup.All<ScoreInfo>().Count(), Is.EqualTo(6));
                }

                Assert.That(result.MergedHashGroups, Is.EqualTo(1));
                Assert.That(result.RemovedBeatmaps, Is.EqualTo(2));
                Assert.That(result.RemovedBeatmapSets, Is.EqualTo(2));
                Assert.That(result.ReassignedScores, Is.EqualTo(3));

                realm.Run(r =>
                {
                    Assert.That(r.All<BeatmapSetInfo>().Count(), Is.EqualTo(1));
                    Assert.That(r.Find<BeatmapSetInfo>(localSet.SetId), Is.Null);
                    Assert.That(r.Find<BeatmapSetInfo>(graveyardSet.SetId), Is.Null);

                    var remainingSet = r.Find<BeatmapSetInfo>(rankedSet.SetId);
                    Assert.That(remainingSet, Is.Not.Null);
                    Assert.That(remainingSet!.Beatmaps.Count, Is.EqualTo(2));

                    Guid survivorId = rankedSet.Beatmaps[shared_hash];
                    var sharedBeatmaps = r.All<BeatmapInfo>().Where(b => b.Hash == shared_hash).ToList();
                    Assert.That(sharedBeatmaps.Count, Is.EqualTo(1));
                    Assert.That(sharedBeatmaps[0].ID, Is.EqualTo(survivorId));
                    Assert.That(sharedBeatmaps[0].BeatmapSet!.ID, Is.EqualTo(rankedSet.SetId));

                    Assert.That(r.Find<BeatmapInfo>(rankedSet.Beatmaps[unique_hash]), Is.Not.Null);
                    Assert.That(r.Find<BeatmapInfo>(localSet.Beatmaps[shared_hash]), Is.Null);
                    Assert.That(r.Find<BeatmapInfo>(graveyardSet.Beatmaps[shared_hash]), Is.Null);

                    foreach (Guid scoreId in new[] { scoreOnLocal, scoreOnGraveyard, scoreOnRanked, orphanScore })
                    {
                        var score = r.Find<ScoreInfo>(scoreId);
                        Assert.That(score, Is.Not.Null);
                        Assert.That(score!.BeatmapHash, Is.EqualTo(shared_hash));
                        Assert.That(score.BeatmapInfo, Is.Not.Null);
                        Assert.That(score.BeatmapInfo!.ID, Is.EqualTo(survivorId));
                    }

                    Assert.That(r.Find<ScoreInfo>(scoreOnUnique)!.BeatmapInfo!.ID, Is.EqualTo(rankedSet.Beatmaps[unique_hash]));
                    Assert.That(r.Find<ScoreInfo>(unrelatedScore)!.BeatmapInfo, Is.Null);
                });

                EzBeatmapHashMergeResult secondRun = service.Merge();

                Assert.That(secondRun.MergedHashGroups, Is.EqualTo(0));
                Assert.That(secondRun.RemovedBeatmaps, Is.EqualTo(0));
                Assert.That(secondRun.RemovedBeatmapSets, Is.EqualTo(0));
                Assert.That(secondRun.ReassignedScores, Is.EqualTo(0));
            });
        }

        [Test]
        public void Keeps_lower_priority_set_when_it_still_has_other_difficulties()
        {
            RunTestWithRealm((realm, storage) =>
            {
                const string other_hash = "hash-other";
                SeededSet pendingSet = null!;
                SeededSet rankedSet = null!;
                Guid scoreOnPending = default;

                realm.Write(r =>
                {
                    var ruleset = addRuleset(r);
                    DateTimeOffset baseDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

                    pendingSet = seedSet(r, ruleset, BeatmapOnlineStatus.Pending, baseDate.AddDays(-1), shared_hash, other_hash);
                    rankedSet = seedSet(r, ruleset, BeatmapOnlineStatus.Ranked, baseDate, shared_hash);

                    scoreOnPending = seedScore(r, ruleset, pendingSet.Beatmaps[shared_hash], shared_hash);
                });

                var service = new EzBeatmapHashMergeService(realm, storage);
                EzBeatmapHashMergeResult result = service.BackUpAndMerge();

                Assert.That(result.MergedHashGroups, Is.EqualTo(1));
                Assert.That(result.RemovedBeatmaps, Is.EqualTo(1));
                Assert.That(result.RemovedBeatmapSets, Is.EqualTo(0));
                Assert.That(result.ReassignedScores, Is.EqualTo(1));

                realm.Run(r =>
                {
                    Assert.That(r.All<BeatmapSetInfo>().Count(), Is.EqualTo(2));

                    var pending = r.Find<BeatmapSetInfo>(pendingSet.SetId);
                    Assert.That(pending, Is.Not.Null);
                    Assert.That(pending!.Status, Is.EqualTo(BeatmapOnlineStatus.Pending));
                    Assert.That(pending.Beatmaps.Count, Is.EqualTo(1));
                    Assert.That(pending.Beatmaps.Single().ID, Is.EqualTo(pendingSet.Beatmaps[other_hash]));
                    Assert.That(pending.Files.Any(f => f.File.Hash == shared_hash), Is.False);
                    Assert.That(pending.Files.Any(f => f.File.Hash == other_hash), Is.True);

                    var ranked = r.Find<BeatmapSetInfo>(rankedSet.SetId);
                    Assert.That(ranked, Is.Not.Null);
                    Assert.That(ranked!.Beatmaps.Count, Is.EqualTo(1));
                    Assert.That(ranked.Beatmaps.Single().ID, Is.EqualTo(rankedSet.Beatmaps[shared_hash]));
                    Assert.That(ranked.Files.Any(f => f.File.Hash == shared_hash), Is.True);

                    var score = r.Find<ScoreInfo>(scoreOnPending);
                    Assert.That(score!.BeatmapInfo!.ID, Is.EqualTo(rankedSet.Beatmaps[shared_hash]));
                });
            });
        }

        [Test]
        public void Same_status_keeps_earlier_added_set()
        {
            RunTestWithRealm((realm, storage) =>
            {
                SeededSet olderSet = null!;
                SeededSet newerSet = null!;

                realm.Write(r =>
                {
                    var ruleset = addRuleset(r);
                    DateTimeOffset baseDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

                    olderSet = seedSet(r, ruleset, BeatmapOnlineStatus.Pending, baseDate, shared_hash);
                    newerSet = seedSet(r, ruleset, BeatmapOnlineStatus.Pending, baseDate.AddHours(1), shared_hash);
                });

                var result = new EzBeatmapHashMergeService(realm, storage).Merge();

                Assert.That(result.RemovedBeatmaps, Is.EqualTo(1));
                Assert.That(result.RemovedBeatmapSets, Is.EqualTo(1));

                realm.Run(r =>
                {
                    Assert.That(r.Find<BeatmapSetInfo>(olderSet.SetId), Is.Not.Null);
                    Assert.That(r.Find<BeatmapSetInfo>(newerSet.SetId), Is.Null);
                    Assert.That(r.All<BeatmapInfo>().Single(b => b.Hash == shared_hash).ID, Is.EqualTo(olderSet.Beatmaps[shared_hash]));
                });
            });
        }

        [Test]
        public void Status_priority_selects_expected_winners()
        {
            RunTestWithRealm((realm, storage) =>
            {
                const string loved_hash = "hash-loved-wins";
                const string approved_hash = "hash-approved-wins";
                const string ranked_hash = "hash-ranked-wins";

                SeededSet lovedWinner = null!;
                SeededSet approvedWinner = null!;
                SeededSet rankedWinner = null!;

                realm.Write(r =>
                {
                    var ruleset = addRuleset(r);
                    DateTimeOffset baseDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

                    // The higher-priority set is deliberately added later so DateAdded cannot mask status priority.
                    seedSet(r, ruleset, BeatmapOnlineStatus.None, baseDate, loved_hash);
                    seedSet(r, ruleset, BeatmapOnlineStatus.Graveyard, baseDate.AddMinutes(1), loved_hash);
                    seedSet(r, ruleset, BeatmapOnlineStatus.WIP, baseDate.AddMinutes(2), loved_hash);
                    seedSet(r, ruleset, BeatmapOnlineStatus.Pending, baseDate.AddMinutes(3), loved_hash);
                    lovedWinner = seedSet(r, ruleset, BeatmapOnlineStatus.Loved, baseDate.AddMinutes(4), loved_hash);

                    seedSet(r, ruleset, BeatmapOnlineStatus.Pending, baseDate, approved_hash);
                    seedSet(r, ruleset, BeatmapOnlineStatus.Qualified, baseDate.AddMinutes(1), approved_hash);
                    approvedWinner = seedSet(r, ruleset, BeatmapOnlineStatus.Approved, baseDate.AddMinutes(2), approved_hash);

                    seedSet(r, ruleset, BeatmapOnlineStatus.Qualified, baseDate, ranked_hash);
                    rankedWinner = seedSet(r, ruleset, BeatmapOnlineStatus.Ranked, baseDate.AddMinutes(1), ranked_hash);
                });

                var result = new EzBeatmapHashMergeService(realm, storage).Merge();

                Assert.That(result.MergedHashGroups, Is.EqualTo(3));
                Assert.That(result.RemovedBeatmaps, Is.EqualTo(7));
                Assert.That(result.RemovedBeatmapSets, Is.EqualTo(7));

                realm.Run(r =>
                {
                    Assert.That(r.All<BeatmapSetInfo>().Count(), Is.EqualTo(3));
                    Assert.That(r.All<BeatmapInfo>().Single(b => b.Hash == loved_hash).ID, Is.EqualTo(lovedWinner.Beatmaps[loved_hash]));
                    Assert.That(r.All<BeatmapInfo>().Single(b => b.Hash == approved_hash).ID, Is.EqualTo(approvedWinner.Beatmaps[approved_hash]));
                    Assert.That(r.All<BeatmapInfo>().Single(b => b.Hash == ranked_hash).ID, Is.EqualTo(rankedWinner.Beatmaps[ranked_hash]));
                });
            });
        }

        [Test]
        public void Async_merge_runs_in_background_reports_phases_and_backs_up_first()
        {
            RunTestWithRealmAsync(async (realm, storage) =>
            {
                SeededSet localSet = null!;
                SeededSet rankedSet = null!;

                realm.Write(r =>
                {
                    var ruleset = addRuleset(r);
                    DateTimeOffset baseDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

                    localSet = seedSet(r, ruleset, BeatmapOnlineStatus.None, baseDate, shared_hash);
                    rankedSet = seedSet(r, ruleset, BeatmapOnlineStatus.Ranked, baseDate.AddDays(1), shared_hash);
                });

                var progress = new RecordingProgress();
                var service = new EzBeatmapHashMergeService(realm, storage);
                EzBeatmapHashMergeResult result = await service.BackUpAndMergeAsync(progress);

                Assert.That(progress.Phases, Is.EqualTo(new[] { EzBeatmapHashMergePhase.BackingUp, EzBeatmapHashMergePhase.Merging }));
                Assert.That(result.BackupPath, Does.StartWith(EzBeatmapHashMergeService.BACKUP_DIRECTORY_NAME + "/"));
                Assert.That(storage.Exists(result.BackupPath), Is.True);
                Assert.That(result.MergedHashGroups, Is.EqualTo(1));
                Assert.That(result.RemovedBeatmaps, Is.EqualTo(1));
                Assert.That(result.RemovedBeatmapSets, Is.EqualTo(1));

                realm.Run(r =>
                {
                    Assert.That(r.Find<BeatmapSetInfo>(localSet.SetId), Is.Null);
                    Assert.That(r.Find<BeatmapSetInfo>(rankedSet.SetId), Is.Not.Null);
                    Assert.That(r.All<BeatmapInfo>().Single(b => b.Hash == shared_hash).ID, Is.EqualTo(rankedSet.Beatmaps[shared_hash]));
                });
            });
        }

        [Test]
        public void Ignores_protected_sets_and_empty_hashes()
        {
            RunTestWithRealm((realm, storage) =>
            {
                SeededSet protectedSet = null!;
                SeededSet rankedSet = null!;
                SeededSet emptyHashA = null!;
                SeededSet emptyHashB = null!;

                realm.Write(r =>
                {
                    var ruleset = addRuleset(r);
                    DateTimeOffset baseDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

                    protectedSet = seedSet(r, ruleset, BeatmapOnlineStatus.None, baseDate, shared_hash);
                    r.Find<BeatmapSetInfo>(protectedSet.SetId)!.Protected = true;
                    rankedSet = seedSet(r, ruleset, BeatmapOnlineStatus.Ranked, baseDate.AddDays(1), shared_hash);

                    emptyHashA = seedSet(r, ruleset, BeatmapOnlineStatus.Pending, baseDate);
                    emptyHashB = seedSet(r, ruleset, BeatmapOnlineStatus.Pending, baseDate.AddDays(1));
                });

                var result = new EzBeatmapHashMergeService(realm, storage).Merge();

                Assert.That(result.MergedHashGroups, Is.EqualTo(0));
                Assert.That(result.RemovedBeatmaps, Is.EqualTo(0));
                Assert.That(result.RemovedBeatmapSets, Is.EqualTo(0));

                realm.Run(r =>
                {
                    Assert.That(r.All<BeatmapSetInfo>().Count(), Is.EqualTo(4));
                    Assert.That(r.Find<BeatmapSetInfo>(protectedSet.SetId), Is.Not.Null);
                    Assert.That(r.Find<BeatmapSetInfo>(rankedSet.SetId), Is.Not.Null);
                    Assert.That(r.Find<BeatmapSetInfo>(emptyHashA.SetId), Is.Not.Null);
                    Assert.That(r.Find<BeatmapSetInfo>(emptyHashB.SetId), Is.Not.Null);
                    Assert.That(r.All<BeatmapInfo>().Where(b => b.Hash == shared_hash).Count(), Is.EqualTo(2));
                });
            });
        }

        private static RulesetInfo addRuleset(Realm r)
        {
            var ruleset = new RulesetInfo
            {
                OnlineID = 3,
                ShortName = "mania",
                Name = "osu!mania",
                Available = true,
            };
            r.Add(ruleset);
            return ruleset;
        }

        private static SeededSet seedSet(Realm r, RulesetInfo ruleset, BeatmapOnlineStatus status, DateTimeOffset dateAdded, params string[] hashes)
        {
            var set = new BeatmapSetInfo
            {
                Status = status,
                DateAdded = dateAdded,
                Hash = Guid.NewGuid().ToString("N"),
            };

            r.Add(set);
            var beatmaps = new Dictionary<string, Guid>();

            for (int i = 0; i < hashes.Length; i++)
            {
                string hash = hashes[i];
                var metadata = new BeatmapMetadata
                {
                    Title = $"title-{hash}-{i}",
                    Artist = "artist",
                    Author = new RealmUser { Username = "mapper" },
                };

                var beatmap = new BeatmapInfo(ruleset, new BeatmapDifficulty(), metadata)
                {
                    Hash = hash,
                    MD5Hash = hash,
                    DifficultyName = $"diff-{i}",
                    OnlineID = i + 1,
                    BeatmapSet = set,
                };

                r.Add(beatmap);
                set.Beatmaps.Add(beatmap);

                if (!string.IsNullOrEmpty(hash))
                {
                    RealmFile? file = r.Find<RealmFile>(hash);

                    if (file == null)
                    {
                        file = new RealmFile { Hash = hash };
                        r.Add(file);
                    }

                    set.Files.Add(new RealmNamedFileUsage(file, $"{hash}-{i}.osu"));
                }

                beatmaps[hash] = beatmap.ID;
            }

            return new SeededSet(set.ID, beatmaps);
        }

        private static Guid seedScore(Realm r, RulesetInfo ruleset, Guid? beatmapId, string beatmapHash)
        {
            var score = new ScoreInfo(ruleset: ruleset, realmUser: new RealmUser { Username = "player" })
            {
                BeatmapInfo = beatmapId.HasValue ? r.Find<BeatmapInfo>(beatmapId.Value) : null,
                BeatmapHash = beatmapHash,
                TotalScore = 1_000_000,
            };

            r.Add(score);
            return score.ID;
        }

        private sealed record SeededSet(Guid SetId, Dictionary<string, Guid> Beatmaps);

        private sealed class RecordingProgress : IProgress<EzBeatmapHashMergePhase>
        {
            public List<EzBeatmapHashMergePhase> Phases { get; } = new List<EzBeatmapHashMergePhase>();

            public void Report(EzBeatmapHashMergePhase value)
            {
                lock (Phases)
                    Phases.Add(value);
            }
        }
    }
}
