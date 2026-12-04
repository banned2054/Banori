using Banori.Core.Rules.Selection;
using Banori.Core.Torrents;
using Banori.Data;
using Banori.Features.Downloads;
using Banori.Features.Settings;
using Banori.Integrations.Qbittorrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Banori.Tests.Downloads;

/// <summary>下载任务列表查询层筛选测试：直接落库构造历史任务，验证 SQL 端搜索、分页与分组等价性。</summary>
public sealed class DownloadTaskQueriesFilterTests
{
    private static DownloadTaskQueries CreateQueries(DownloadServiceTests.TestHarness harness) =>
        new(harness.Provider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>());

    private static async Task<DownloadTaskListPage> QueryAsync(
        DownloadServiceTests.TestHarness harness, DownloadTaskListFilter? filter = null)
    {
        var queries = CreateQueries(harness);
        return await queries.ListAsync(filter ?? new DownloadTaskListFilter());
    }

    [Fact]
    public async Task StatusGroups_ExcludingAllShowsNothing_AndEmptyExclusionMatchesUnfiltered()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        await DownloadTaskListTestSeed.SeedAsync(harness,
        [
            DownloadTaskListTestSeed.NewTask("Sel - 完成", DownloadTaskListTestSeed.At(0)),
            DownloadTaskListTestSeed.NewTask("Sel - 下载中", DownloadTaskListTestSeed.At(1),
                                             DownloadTaskStatus.Downloading),
            DownloadTaskListTestSeed.NewTask("Sel - 失败", DownloadTaskListTestSeed.At(2), DownloadTaskStatus.Failed)
        ]);

        var unfiltered = await QueryAsync(harness, new DownloadTaskListFilter());
        var noneExcluded = await QueryAsync(harness, new DownloadTaskListFilter
        {
            ExcludedStatusGroups = new HashSet<DownloadStatusFilterGroup>()
        });
        var allExcluded = await QueryAsync(harness, new DownloadTaskListFilter
        {
            ExcludedStatusGroups = DownloadStatusFilter.CreateAllGroups()
        });

        Assert.Multiple(
                        () => Assert.Equal(3, unfiltered.TotalCount),
                        () => Assert.Equal(unfiltered.Items.Select(item => item.NamingSnapshot),
                                           noneExcluded.Items.Select(item => item.NamingSnapshot)),
                        // 仅列出实际存在的状态及数量。
                        () => Assert.Equal(
                        [
                            new DownloadFilterOption<DownloadStatusFilterGroup>(DownloadStatusFilterGroup.Downloading, 1),
                            new DownloadFilterOption<DownloadStatusFilterGroup>(DownloadStatusFilterGroup.Completed, 1),
                            new DownloadFilterOption<DownloadStatusFilterGroup>(DownloadStatusFilterGroup.Failed, 1)
                        ], unfiltered.Facets.StatusGroups),
                        // 全部排除时列表为空，但状态面板排除自身条件后仍保留现有状态供勾回。
                        () => Assert.Equal(0, allExcluded.TotalCount),
                        () => Assert.Empty(allExcluded.Items),
                        () => Assert.Equal(unfiltered.Facets.StatusGroups, allExcluded.Facets.StatusGroups),
                        // 联动下：其他维度应用了状态筛选，因此语言面板为空。
                        () => Assert.Empty(allExcluded.Facets.Languages));
    }

    [Fact]
    public async Task Search_ReachesTasksBeyondLatestFiveHundred()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        await DownloadTaskListTestSeed.SeedAsync(harness,
                                                 Enumerable.Range(0, 505)
                                                           .Select(index =>
                                                                       DownloadTaskListTestSeed
                                                                          .NewTask($"Bulk - {index:0000}",
                                                                                    DownloadTaskListTestSeed
                                                                                       .At(index))));

        var all = await QueryAsync(harness);
        Assert.Multiple(() => Assert.Equal(505, all.TotalCount), () => Assert.Equal(6, all.TotalPages),
                        () => Assert.Equal(100, all.Items.Count));

        var oldest = await QueryAsync(harness, new DownloadTaskListFilter { SearchText = "Bulk - 0000" });
        var item   = Assert.Single(oldest.Items);
        Assert.Multiple(() => Assert.Equal("Bulk - 0000", item.NamingSnapshot),
                        () => Assert.Equal(1, oldest.TotalCount));

        var partial = await QueryAsync(harness, new DownloadTaskListFilter { SearchText = "Bulk - 05" });
        Assert.Equal(5, partial.TotalCount);
    }

    [Fact]
    public async Task Pagination_StableOrder_NoGapOrOverlap()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        // 两行同刻创建：次级 Id 排序保证同刻行的翻页位置确定。
        var tasks = Enumerable.Range(0, 248)
                              .Select(index => DownloadTaskListTestSeed.NewTask($"Page - {index:0000}",
                                                                                    DownloadTaskListTestSeed.At(index)))
                              .Concat([
                                   DownloadTaskListTestSeed.NewTask("Tie A", DownloadTaskListTestSeed.At(600)),
                                   DownloadTaskListTestSeed.NewTask("Tie B", DownloadTaskListTestSeed.At(600))
                               ]).ToList();
        await DownloadTaskListTestSeed.SeedAsync(harness, tasks);

        var first     = await QueryAsync(harness);
        var collected = new List<string?>();
        for (var page = 1; page <= 3; page++)
        {
            var result = await QueryAsync(harness, new DownloadTaskListFilter { Page = page });
            Assert.Multiple(() => Assert.Equal(250, result.TotalCount), () => Assert.Equal(page, result.Page));
            collected.AddRange(result.Items.Select(task => task.NamingSnapshot));
        }

        var repeat = await QueryAsync(harness);
        Assert.Multiple(() => Assert.Equal(250, collected.Count),
                        // 全量翻页恰好覆盖所有任务，不重不漏；重复查询页序确定。
                        () => Assert.Equal(tasks.Select(task => task.NamingSnapshot)
                                                .OrderBy(name => name, StringComparer.Ordinal),
                                           collected.OrderBy(name => name, StringComparer.Ordinal)),
                        () => Assert.Equal(first.Items.Select(task => task.Id),
                                           repeat.Items.Select(task => task.Id)));
        var last = await QueryAsync(harness, new DownloadTaskListFilter { Page = 3 });
        Assert.Equal(50, last.Items.Count);
    }

    [Fact]
    public async Task Pagination_ClampsOutOfRangePage()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        await DownloadTaskListTestSeed.SeedAsync(harness, Enumerable.Range(0, 5)
                                                                    .Select(index => DownloadTaskListTestSeed.NewTask(
                                                                                 $"Few - {index}",
                                                                                 DownloadTaskListTestSeed.At(index))));

        var beyond = await QueryAsync(harness, new DownloadTaskListFilter { Page = 99 });
        Assert.Multiple(() => Assert.Equal(1, beyond.Page), () => Assert.Equal(5, beyond.Items.Count));

        var zero = await QueryAsync(harness, new DownloadTaskListFilter { Page = 0 });
        Assert.Equal(1, zero.Page);
    }

    [Fact]
    public async Task Search_IgnoresCaseAndWhitespace()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        await DownloadTaskListTestSeed.SeedAsync(harness,
        [
            DownloadTaskListTestSeed.NewTask("LoliHouse Frieren - 01", DownloadTaskListTestSeed.At(0),
                                             ingredients : DownloadTaskListTestSeed.Ingredients("LoliHouse", "简")),
            DownloadTaskListTestSeed.NewTask("VCB-Studio 葬送的芙莉莲 - 02", DownloadTaskListTestSeed.At(1),
                                             ingredients : DownloadTaskListTestSeed.Ingredients("VCB-Studio", "繁"))
        ]);

        var lowerCase = await QueryAsync(harness, new DownloadTaskListFilter { SearchText = "lolihouse" });
        Assert.Equal(1, lowerCase.TotalCount);

        var chinese = await QueryAsync(harness, new DownloadTaskListFilter { SearchText = "芙莉莲" });
        Assert.Equal("VCB-Studio 葬送的芙莉莲 - 02", Assert.Single(chinese.Items).NamingSnapshot);

        var blank = await QueryAsync(harness, new DownloadTaskListFilter { SearchText = "   " });
        Assert.Equal(2, blank.TotalCount);
    }

    [Fact]
    public async Task Search_TreatsLikeWildcardsAsLiteral()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        await DownloadTaskListTestSeed.SeedAsync(harness,
        [
            DownloadTaskListTestSeed.NewTask("分_01测试", DownloadTaskListTestSeed.At(0)),
            DownloadTaskListTestSeed.NewTask("分X01测试", DownloadTaskListTestSeed.At(1)),
            DownloadTaskListTestSeed.NewTask("100%完成", DownloadTaskListTestSeed.At(2)),
            DownloadTaskListTestSeed.NewTask("200完成", DownloadTaskListTestSeed.At(3)),
            DownloadTaskListTestSeed.NewTask("普通任务", DownloadTaskListTestSeed.At(4),
                                             ingredients : DownloadTaskListTestSeed.Ingredients("50%Off"))
        ]);

        var underscore = await QueryAsync(harness, new DownloadTaskListFilter { SearchText = "分_01" });
        Assert.Equal(["分_01测试"], underscore.Items.Select(task => task.NamingSnapshot).ToList());

        var percent = await QueryAsync(harness, new DownloadTaskListFilter { SearchText = "100%" });
        Assert.Equal(["100%完成"], percent.Items.Select(task => task.NamingSnapshot).ToList());

        var percentPrefix = await QueryAsync(harness, new DownloadTaskListFilter { SearchText = "%完成" });
        Assert.Equal(["100%完成"], percentPrefix.Items.Select(task => task.NamingSnapshot).ToList());

        var groupPercent = await QueryAsync(harness, new DownloadTaskListFilter { SearchText = "50%O" });
        Assert.Equal(["普通任务"], groupPercent.Items.Select(task => task.NamingSnapshot).ToList());
    }

    [Fact]
    public async Task Search_MatchesSubjectFeedItemAndChineseGroup_ButNotLanguage()
    {
        using var harness     = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        var       subjectTask = DownloadTaskListTestSeed.NewTask("词条任务", DownloadTaskListTestSeed.At(0));
        var chineseGroup = DownloadTaskListTestSeed.NewTask("神盟任务", DownloadTaskListTestSeed.At(1),
                                                            subjectId : null,
                                                            ingredients : DownloadTaskListTestSeed.Ingredients("神盟"));
        var languageOnly = DownloadTaskListTestSeed.NewTask("纯语言任务", DownloadTaskListTestSeed.At(2),
                                                            subjectId : null,
                                                            ingredients :
                                                            DownloadTaskListTestSeed.Ingredients("VCB-Studio", "简"));
        var feedTask = DownloadTaskListTestSeed.NewTask("种子名任务", DownloadTaskListTestSeed.At(3),
                                                        subjectId : null);
        await using (var db = await harness.CreateDbContextAsync())
        {
            var subscriptionId = Guid.NewGuid();
            var feedItemId     = Guid.NewGuid();
            db.MediaSubscriptions.Add(new MediaSubscription
            {
                Id                     = subscriptionId, Name = "订阅", FeedUrlProtected = "protected",
                RefreshIntervalMinutes = 60, CreatedAtUtc     = DownloadTaskListTestSeed.Base,
                UpdatedAtUtc           = DownloadTaskListTestSeed.Base
            });
            db.FeedItems.Add(new FeedItem
            {
                Id    = feedItemId, SubscriptionId         = subscriptionId, StableId = "stable-search",
                Title = "FeedTitle特例 - 03", FirstSeenAtUtc = DownloadTaskListTestSeed.Base
            });
            feedTask.FeedItemId = feedItemId;
            db.DownloadTasks.AddRange(subjectTask, chineseGroup, languageOnly, feedTask);
            await db.SaveChangesAsync();
        }

        var subjectName = await QueryAsync(harness, new DownloadTaskListFilter { SearchText = "测试作品" });
        Assert.Equal(["词条任务"], subjectName.Items.Select(task => task.NamingSnapshot).ToList());

        var feedTitle = await QueryAsync(harness, new DownloadTaskListFilter { SearchText = "FeedTitle特例" });
        Assert.Equal(["种子名任务"], feedTitle.Items.Select(task => task.NamingSnapshot).ToList());

        var groupChinese = await QueryAsync(harness, new DownloadTaskListFilter { SearchText = "神盟" });
        Assert.Equal(["神盟任务"], groupChinese.Items.Select(task => task.NamingSnapshot).ToList());

        // 语言值不是搜索字段：搜「简」不得命中语言为简的任务。
        var language = await QueryAsync(harness, new DownloadTaskListFilter { SearchText = "简" });
        Assert.Empty(language.Items);
    }

    [Fact]
    public async Task Search_FallsBackToOriginalName_WhenChineseNameBlank()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        await using (var db = await harness.CreateDbContextAsync())
        {
            db.MediaSubjects.AddRange(new MediaSubject
                                      {
                                          Id          = 43, Name = "FallbackEmptyCn", NameCn = "", Platform = "TV",
                                          CachedAtUtc = DownloadTaskListTestSeed.Base
                                      },
                                      new MediaSubject
                                      {
                                          Id          = 44, Name = "FallbackBlankCn", NameCn = "   ", Platform = "TV",
                                          CachedAtUtc = DownloadTaskListTestSeed.Base
                                      });
            await db.SaveChangesAsync();
        }

        await DownloadTaskListTestSeed.SeedAsync(harness,
        [
            DownloadTaskListTestSeed.NewTask("空中文回退", DownloadTaskListTestSeed.At(0), subjectId : 43),
            DownloadTaskListTestSeed.NewTask("空白中文回退", DownloadTaskListTestSeed.At(1), subjectId : 44),
            DownloadTaskListTestSeed.NewTask("有效中文名", DownloadTaskListTestSeed.At(2))
        ]);

        // 中文名缺失或空白时按原名列匹配：关键词只出现在原名，其余搜索字段均不含。
        var fallback = await QueryAsync(harness, new DownloadTaskListFilter { SearchText = "Fallback" });
        Assert.Equal(["空白中文回退", "空中文回退"],
                     fallback.Items.Select(task => task.NamingSnapshot).ToList());

        var byChinese = await QueryAsync(harness, new DownloadTaskListFilter { SearchText = "测试作品" });
        Assert.Equal(["有效中文名"], byChinese.Items.Select(task => task.NamingSnapshot).ToList());

        // 中文名有效时不回落原名：原名关键词不得命中显示标题为中文名的任务。
        var byOriginal = await QueryAsync(harness, new DownloadTaskListFilter { SearchText = "Test Subject" });
        Assert.Empty(byOriginal.Items);
    }

    [Fact]
    public async Task StatusGroups_MirrorDisplayPhaseBucketing()
    {
        using var harness       = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        var       mappingIntent = new DownloadVerificationIntent { CreatedAtUtc = DownloadTaskListTestSeed.Base };
        var requestedIntent = new DownloadVerificationIntent
        {
            CreatedAtUtc = DownloadTaskListTestSeed.Base, Step = DownloadVerificationStep.Requested
        };
        var unconfirmedIntent = new DownloadVerificationIntent
        {
            CreatedAtUtc = DownloadTaskListTestSeed.Base, Step = DownloadVerificationStep.Unconfirmed
        };
        var rows = new[]
        {
            DownloadTaskListTestSeed.NewTask("S01", DownloadTaskListTestSeed.At(0),
                                             DownloadTaskStatus.PendingSubmit),
            DownloadTaskListTestSeed.NewTask("S02", DownloadTaskListTestSeed.At(1),
                                             DownloadTaskStatus.Submitting),
            DownloadTaskListTestSeed.NewTask("S03", DownloadTaskListTestSeed.At(2),
                                             DownloadTaskStatus.Downloading),
            DownloadTaskListTestSeed.NewTask("S04", DownloadTaskListTestSeed.At(3),
                                             DownloadTaskStatus.Downloading,
                                             category : QbittorrentTorrentCategory.Checking),
            DownloadTaskListTestSeed.NewTask("S05", DownloadTaskListTestSeed.At(4),
                                             DownloadTaskStatus.Downloading, systemPaused : true,
                                             isolation : DownloadIsolationState.Deleting),
            DownloadTaskListTestSeed.NewTask("S06", DownloadTaskListTestSeed.At(5),
                                             DownloadTaskStatus.Downloading, systemPaused : true,
                                             verificationIntent : mappingIntent.ToJson()),
            DownloadTaskListTestSeed.NewTask("S07", DownloadTaskListTestSeed.At(6),
                                             DownloadTaskStatus.Downloading, systemPaused : true,
                                             preparation : DownloadPreparationStage.ReadyToRun),
            DownloadTaskListTestSeed.NewTask("S08", DownloadTaskListTestSeed.At(7),
                                             DownloadTaskStatus.Downloading, systemPaused : true),
            DownloadTaskListTestSeed.NewTask("S09", DownloadTaskListTestSeed.At(8),
                                             DownloadTaskStatus.Paused, true),
            DownloadTaskListTestSeed.NewTask("S10", DownloadTaskListTestSeed.At(9),
                                             DownloadTaskStatus.Paused),
            DownloadTaskListTestSeed.NewTask("S11", DownloadTaskListTestSeed.At(10),
                                             DownloadTaskStatus.Paused, true,
                                             externalStop : DownloadTaskListTestSeed.At(11)),
            DownloadTaskListTestSeed.NewTask("S12", DownloadTaskListTestSeed.At(12),
                                             DownloadTaskStatus.Paused,
                                             category : QbittorrentTorrentCategory.Checking),
            DownloadTaskListTestSeed.NewTask("S13", DownloadTaskListTestSeed.At(13),
                                             DownloadTaskStatus.Paused,
                                             category : QbittorrentTorrentCategory.Checking,
                                             verificationIntent : requestedIntent.ToJson()),
            // 校验未确认：Paused 状态但展示阶段归「准备与校验中」，SQL 过滤必须与 GroupOf 一致。
            DownloadTaskListTestSeed.NewTask("S13U", DownloadTaskListTestSeed.At(13),
                                             DownloadTaskStatus.Paused,
                                             verificationIntent : unconfirmedIntent.ToJson()),
            // 人工暂停优先：未确认意图保留人工暂停时展示为 PausedManually，归「已暂停」桶。
            DownloadTaskListTestSeed.NewTask("S13UM", DownloadTaskListTestSeed.At(13),
                                             DownloadTaskStatus.Paused, true,
                                             verificationIntent : unconfirmedIntent.ToJson()),
            DownloadTaskListTestSeed.NewTask("S14", DownloadTaskListTestSeed.At(14)),
            DownloadTaskListTestSeed.NewTask("S15", DownloadTaskListTestSeed.At(15),
                                             pendingSavePath : "/tmp/staging"),
            DownloadTaskListTestSeed.NewTask("S16", DownloadTaskListTestSeed.At(16),
                                             DownloadTaskStatus.Failed),
            DownloadTaskListTestSeed.NewTask("S17", DownloadTaskListTestSeed.At(17),
                                             DownloadTaskStatus.Lost),
            DownloadTaskListTestSeed.NewTask("S18", DownloadTaskListTestSeed.At(18),
                                             DownloadTaskStatus.Replaced)
        };
        await DownloadTaskListTestSeed.SeedAsync(harness, rows);

        // 期望以生产派生链为准：真实投影出视图后经 GroupOf 归组，SQL 谓词必须与之一致。
        // 缺种任务（Completed + TorrentMissingAtUtc != null）有意跨「已完成」与「丢失」两个分组：
        // Status 与 Phase 都保留 Completed，GroupOf(Phase) 只能给出单值，故这类任务不参与此处的
        // 单值等价性计算；其跨分组归属由 StatusGroups_TorrentMissingTaskBelongsToBoth... 专门固化。
        // 本用例 seed 不含缺种任务，单值归组断言仍成立。
        var all = await QueryAsync(harness);
        Assert.Equal(rows.Length, all.TotalCount);
        var covered = 0;
        foreach (var group in DownloadStatusFilter.Choices)
        {
            var expected = all.Items.Where(view => DownloadStatusFilter.GroupOf(view.Phase) == group)
                              .Select(view => view.NamingSnapshot)
                              .OrderBy(name => name, StringComparer.Ordinal)
                              .ToList();
            var result = await QueryAsync(harness, new DownloadTaskListFilter { ExcludedStatusGroups = ExcludeExcept(group) });
            covered += expected.Count;
            Assert.Multiple(
                            () => Assert.Equal(expected, result.Items.Select(task => task.NamingSnapshot)
                                                               .OrderBy(name => name, StringComparer.Ordinal).ToList()),
                            () => Assert.Equal(expected.Count, result.TotalCount));
        }

        // 分组是任务集合的划分：并集覆盖全部任务，页面取消勾选某个分组才等价于“只看其余分组”。
        Assert.Equal(all.TotalCount, covered);

        // 同一 Unconfirmed 意图按是否保留人工暂停分属两个桶：不能因 JSON 条件同时被排除或重复计入。
        var pausedNames = (await QueryAsync(harness, new DownloadTaskListFilter
        {
            ExcludedStatusGroups = ExcludeExcept(DownloadStatusFilterGroup.Paused)
        })).Items.Select(task => task.NamingSnapshot).ToList();
        var preparingNames = (await QueryAsync(harness, new DownloadTaskListFilter
        {
            ExcludedStatusGroups = ExcludeExcept(DownloadStatusFilterGroup.PreparingChecking)
        })).Items.Select(task => task.NamingSnapshot).ToList();
        Assert.Contains("S13UM", pausedNames);
        Assert.DoesNotContain("S13UM", preparingNames);
        Assert.Contains("S13U", preparingNames);
        Assert.DoesNotContain("S13U", pausedNames);
    }

    [Fact]
    public async Task StatusGroups_TorrentMissingTaskBelongsToBothCompletedAndLost_WithoutDuplicate()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        var       missing = DownloadTaskListTestSeed.NewTask("缺种任务", DownloadTaskListTestSeed.At(0));
        missing.TorrentMissingAtUtc = DownloadTaskListTestSeed.At(1);
        var completed = DownloadTaskListTestSeed.NewTask("普通完成", DownloadTaskListTestSeed.At(2));
        await DownloadTaskListTestSeed.SeedAsync(harness, [missing, completed]);

        var lost = await QueryAsync(harness, new DownloadTaskListFilter
        {
            ExcludedStatusGroups = ExcludeExcept(DownloadStatusFilterGroup.Lost)
        });
        var done = await QueryAsync(harness, new DownloadTaskListFilter
        {
            ExcludedStatusGroups = ExcludeExcept(DownloadStatusFilterGroup.Completed)
        });
        var both = await QueryAsync(harness, new DownloadTaskListFilter
        {
            ExcludedStatusGroups = ExcludeExcept(DownloadStatusFilterGroup.Lost, DownloadStatusFilterGroup.Completed)
        });
        var neither = await QueryAsync(harness, new DownloadTaskListFilter
        {
            ExcludedStatusGroups = Groups(DownloadStatusFilterGroup.Lost, DownloadStatusFilterGroup.Completed)
        });

        Assert.Multiple(() => Assert.Equal(["缺种任务"], lost.Items.Select(item => item.NamingSnapshot).ToList()),
                        // 历史完成语义保留：缺种任务仍在「已完成」中，普通完成任务也仍在。
                        () => Assert.Equal(["普通完成", "缺种任务"],
                                           done.Items.Select(item => item.NamingSnapshot)
                                               .OrderBy(name => name, StringComparer.Ordinal).ToList()),
                        // 两个分组同时勾选：各命中一次，但结果集不重复。
                        () => Assert.Equal(2, both.TotalCount),
                        () => Assert.Equal(2, both.Items.Count),
                        () => Assert.Equal(2, both.Items.Select(item => item.Id).Distinct().Count()),
                        // 两个分组都排除时缺种任务才会隐藏。
                        () => Assert.Equal(0, neither.TotalCount),
                        // 缺种任务同时计入「已完成」与「丢失」的面板计数。
                        () => Assert.Equal(
                        [
                            new DownloadFilterOption<DownloadStatusFilterGroup>(DownloadStatusFilterGroup.Completed, 2),
                            new DownloadFilterOption<DownloadStatusFilterGroup>(DownloadStatusFilterGroup.Lost, 1)
                        ], both.Facets.StatusGroups));
        var view = Assert.Single(lost.Items);
        Assert.Multiple(() => Assert.True(view.IsTorrentMissing),
                        () => Assert.Equal(DownloadTaskStatus.Completed, view.Status));
    }

    [Fact]
    public async Task Languages_FiltersCombineWithStatus_AndSentinelMatchesMissing()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        await DownloadTaskListTestSeed.SeedAsync(harness, [
            DownloadTaskListTestSeed.NewTask("简体已完成", DownloadTaskListTestSeed.At(0),
                                             ingredients : DownloadTaskListTestSeed.Ingredients("VCB-Studio", "简")),
            DownloadTaskListTestSeed.NewTask("繁体已完成", DownloadTaskListTestSeed.At(1),
                                             ingredients : DownloadTaskListTestSeed.Ingredients("VCB-Studio", "繁")),
            DownloadTaskListTestSeed.NewTask("无语言任务", DownloadTaskListTestSeed.At(2)),
            DownloadTaskListTestSeed.NewTask("简体已失败", DownloadTaskListTestSeed.At(3),
                                             DownloadTaskStatus.Failed,
                                             ingredients : DownloadTaskListTestSeed.Ingredients("LoliHouse", "简"))
        ]);

        var simplified = await QueryAsync(harness,
                                          new DownloadTaskListFilter { ExcludedLanguages = Groups("繁", "") });
        Assert.Equal(2, simplified.TotalCount);

        var simplifiedOrNone = await QueryAsync(harness,
                                                new DownloadTaskListFilter { ExcludedLanguages = Groups("繁") });
        Assert.Equal(3, simplifiedOrNone.TotalCount);

        var none = await QueryAsync(harness, new DownloadTaskListFilter { ExcludedLanguages = Groups("简", "繁") });
        Assert.Equal(["无语言任务"], none.Items.Select(task => task.NamingSnapshot).ToList());

        var combined = await QueryAsync(harness, new DownloadTaskListFilter
        {
            ExcludedLanguages    = Groups("繁", ""),
            ExcludedStatusGroups = ExcludeExcept(DownloadStatusFilterGroup.Failed)
        });
        Assert.Equal(["简体已失败"], combined.Items.Select(task => task.NamingSnapshot).ToList());

        var traditionalOrNone = await QueryAsync(harness,
                                                 new DownloadTaskListFilter { ExcludedLanguages = Groups("简") });
        Assert.Equal(2, traditionalOrNone.TotalCount);

        var allExcluded = await QueryAsync(harness,
                                           new DownloadTaskListFilter { ExcludedLanguages = Groups("简", "繁", "") });
        Assert.Multiple(() => Assert.Equal(0, allExcluded.TotalCount), () => Assert.Empty(allExcluded.Items));
    }

    [Fact]
    public async Task Languages_OptionsCoverFullHistory_WithSentinelLast()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        var tasks = Enumerable.Range(0, 550)
                              .Select(index => DownloadTaskListTestSeed.NewTask($"无语言 - {index:0000}",
                                                                                    DownloadTaskListTestSeed.At(index)))
                              .Concat(Enumerable.Range(0, 50)
                                                .Select(index => DownloadTaskListTestSeed.NewTask($"有语言 - {index:0000}",
                                                                 DownloadTaskListTestSeed.At(1000 + index),
                                                                 ingredients : DownloadTaskListTestSeed
                                                                    .Ingredients("VCB-Studio", "简"))))
                              .ToList();
        await DownloadTaskListTestSeed.SeedAsync(harness, tasks);

        var page = await QueryAsync(harness);
        Assert.Multiple(() => Assert.Equal(600, page.TotalCount),
                        // 语言选项取自全部历史任务而非最新 500 条；哨兵排在真实语言之后。
                        () => Assert.Equal(
                        [
                            new DownloadFilterOption<string>("简", 50),
                            new DownloadFilterOption<string>("", 550)
                        ], page.Facets.Languages));
    }

    [Fact]
    public async Task FourDimensionalFacets_CrossFilterCountsAndOrderByPriority()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        var selectionSettings = new ManageSelectionRuleSettings(
            harness.Provider.GetRequiredService<IApplicationSettingStore>(),
            NullLogger<ManageSelectionRuleSettings>.Instance);
        await selectionSettings.SaveAsync(SelectionRuleConfig.CreateDefault() with
        {
            Mode       = SelectionMode.Independent,
            GroupOrder = ["喵萌奶茶屋", "LoliHouse"]
        });

        await DownloadTaskListTestSeed.SeedAsync(harness,
        [
            DownloadTaskListTestSeed.NewTask("芙莉莲 - 01", DownloadTaskListTestSeed.At(0),
                                             DownloadTaskStatus.Completed,
                                             ingredients : DownloadTaskListTestSeed.Ingredients("LoliHouse", "简"),
                                             siteSource : "mikan"),
            DownloadTaskListTestSeed.NewTask("芙莉莲 - 02", DownloadTaskListTestSeed.At(1),
                                             DownloadTaskStatus.Downloading,
                                             ingredients : DownloadTaskListTestSeed.Ingredients("喵萌奶茶屋", "简"),
                                             siteSource : "byrbt"),
            DownloadTaskListTestSeed.NewTask("芙莉莲 - 03", DownloadTaskListTestSeed.At(2),
                                             DownloadTaskStatus.Replaced,
                                             ingredients : DownloadTaskListTestSeed.Ingredients("ANi", "繁"),
                                             siteSource : "mikan"),
            // Group 与 Language 相同按无字幕组归一化；无来源归入无来源哨兵。
            DownloadTaskListTestSeed.NewTask("其他番 - 01", DownloadTaskListTestSeed.At(3),
                                             DownloadTaskStatus.Completed,
                                             ingredients : DownloadTaskListTestSeed.Ingredients("简", "简"),
                                             siteSource : null)
        ]);

        var queries = new DownloadTaskQueries(
            harness.Provider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>(),
            selectionRuleSettings : selectionSettings);

        var all = await queries.ListIdsAsync(new DownloadTaskListFilter());
        Assert.Multiple(
                        // 字幕组按择优优先级（喵萌奶茶屋 → LoliHouse）再按组名（ANi），无字幕组最后。
                        () => Assert.Equal(
                        [
                            new DownloadFilterOption<string>("喵萌奶茶屋", 1),
                            new DownloadFilterOption<string>("LoliHouse", 1),
                            new DownloadFilterOption<string>("ANi", 1),
                            new DownloadFilterOption<string>("", 1)
                        ], all.Facets.SubtitleGroups),
                        // 来源按 TorrentSiteSource.AllLabels 规范顺序，无来源最后。
                        () => Assert.Equal(
                        [
                            new DownloadFilterOption<string>("byrbt", 1),
                            new DownloadFilterOption<string>("mikan", 2),
                            new DownloadFilterOption<string>("", 1)
                        ], all.Facets.SiteSources),
                        () => Assert.Equal(4, all.Facets.UnfilteredTotalCount));

        // 交叉联动：搜「芙莉莲」并排除「已替换」后，来源与字幕组只剩符合条件的项，
        // 但状态面板排除自身条件，仍保留「已替换 (1)」供随时勾回。
        var narrowed = await queries.ListIdsAsync(new DownloadTaskListFilter
        {
            SearchText           = "芙莉莲",
            ExcludedStatusGroups = Groups(DownloadStatusFilterGroup.Replaced)
        });
        Assert.Multiple(() => Assert.Equal(2, narrowed.TaskIds.Count),
                        () => Assert.Equal(4, narrowed.Facets.UnfilteredTotalCount),
                        () => Assert.Equal(
                        [
                            new DownloadFilterOption<DownloadStatusFilterGroup>(DownloadStatusFilterGroup.Downloading, 1),
                            new DownloadFilterOption<DownloadStatusFilterGroup>(DownloadStatusFilterGroup.Completed, 1),
                            new DownloadFilterOption<DownloadStatusFilterGroup>(DownloadStatusFilterGroup.Replaced, 1)
                        ], narrowed.Facets.StatusGroups),
                        () => Assert.Equal(
                        [
                            new DownloadFilterOption<string>("byrbt", 1),
                            new DownloadFilterOption<string>("mikan", 1)
                        ], narrowed.Facets.SiteSources),
                        () => Assert.Equal(
                        [
                            new DownloadFilterOption<string>("喵萌奶茶屋", 1),
                            new DownloadFilterOption<string>("LoliHouse", 1)
                        ], narrowed.Facets.SubtitleGroups),
                        () => Assert.Equal([new DownloadFilterOption<string>("简", 2)], narrowed.Facets.Languages));

        // 排除来源 mikan 后，来源面板本身仍保留 mikan (1)，字幕组收窄到只剩喵萌奶茶屋。
        var bySource = await queries.ListIdsAsync(new DownloadTaskListFilter
        {
            SearchText           = "芙莉莲",
            ExcludedStatusGroups = Groups(DownloadStatusFilterGroup.Replaced),
            ExcludedSiteSources  = Groups("mikan")
        });
        Assert.Multiple(() => Assert.Single(bySource.TaskIds),
                        () => Assert.Equal(
                        [
                            new DownloadFilterOption<string>("byrbt", 1),
                            new DownloadFilterOption<string>("mikan", 1)
                        ], bySource.Facets.SiteSources),
                        () => Assert.Equal([new DownloadFilterOption<string>("喵萌奶茶屋", 1)],
                                           bySource.Facets.SubtitleGroups));
    }

    private static HashSet<DownloadStatusFilterGroup> Groups(params DownloadStatusFilterGroup[] groups) => [.. groups];

    private static HashSet<DownloadStatusFilterGroup> ExcludeExcept(params DownloadStatusFilterGroup[] included)
    {
        var excluded = DownloadStatusFilter.CreateAllGroups();
        excluded.ExceptWith(included);
        return excluded;
    }

    private static HashSet<string> Groups(params string[] values) => [.. values];
}

/// <summary>查询层与页面测试共用的下载任务落库种子工厂：字段可控、时间递增、Hash 唯一。</summary>
internal static class DownloadTaskListTestSeed
{
    public static readonly DateTimeOffset Base = new(2026, 9, 25, 4, 0, 0, TimeSpan.Zero);

    public static DateTimeOffset At(int minutes) => Base.AddMinutes(minutes);

    public static TorrentNamingIngredients Ingredients(string? group, string? language = null) =>
        new(null, "标题", "01", 1, group, null, language);

    public static DownloadTask NewTask(
        string                      snapshot,
        DateTimeOffset              createdAtUtc,
        DownloadTaskStatus          status             = DownloadTaskStatus.Completed,
        bool                        userPaused         = false,
        bool                        systemPaused       = false,
        TorrentNamingIngredients?   ingredients        = null,
        string?                     verificationIntent = null,
        QbittorrentTorrentCategory? category           = null,
        DownloadIsolationState      isolation          = DownloadIsolationState.None,
        DownloadPreparationStage    preparation        = DownloadPreparationStage.None,
        string?                     pendingSavePath    = null,
        DateTimeOffset?             externalStop       = null,
        int?                        subjectId          = 42,
        string?                     siteSource         = null) => new()
    {
        Id                        = Guid.NewGuid(),
        InfoHash                  = $"hash-{Guid.NewGuid():N}",
        NamingSnapshot            = snapshot,
        CreatedAtUtc              = createdAtUtc,
        Status                    = status,
        IsUserPaused              = userPaused,
        IsSystemPaused            = systemPaused,
        NamingIngredients         = ingredients?.ToJson(),
        VerificationIntent        = verificationIntent,
        LastObservedCategory      = category,
        IsolationState            = isolation,
        PreparationStage          = preparation,
        PendingSavePath           = pendingSavePath,
        ExternalStopObservedAtUtc = externalStop,
        SubjectId                 = subjectId,
        SiteSource                = siteSource
    };

    public static async Task SeedAsync(
        DownloadServiceTests.TestHarness harness, IEnumerable<DownloadTask> tasks)
    {
        await using var db = await harness.CreateDbContextAsync();
        db.DownloadTasks.AddRange(tasks);
        await db.SaveChangesAsync();
    }
}
