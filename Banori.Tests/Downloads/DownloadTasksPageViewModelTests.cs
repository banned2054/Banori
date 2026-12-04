using Banori.Components.Pages.Downloads;
using Banori.Data;
using Banori.Features.Downloads;
using Banori.Features.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Banori.Tests.Downloads;

public sealed class DownloadTasksPageViewModelTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task PrepareBulkDelete_SelectionChangesWhilePrecheckPending_DoesNotOpenPanel()
    {
        using var harness  = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        var       firstId  = await harness.CreateUploadAsync(TestTorrentBytes.Create("Page A - 01"));
        var       secondId = await harness.CreateUploadAsync(TestTorrentBytes.Create("Page B - 01"));
        await harness.ReconcileAsync();
        var secondHash = TestTorrentBytes.InfoHashOf("Page B - 01");
        Assert.True(harness.Store.Torrents.ContainsKey(secondHash));
        var vm = CreateViewModel(harness);
        await vm.LoadAsync();
        vm.ToggleBatchMode();
        vm.ToggleSelected(firstId);
        var (started, release) = InstallFindGate(harness.Factory, "Page A - 01");

        var prepare = vm.PrepareBulkDeleteAsync();
        await started.Task.WaitAsync(Timeout);
        vm.DeleteFromDownloader = true;
        vm.DeleteFromDownloader = false;
        vm.ToggleSelected(firstId);
        vm.ToggleSelected(secondId);
        release.TrySetResult();
        await prepare.WaitAsync(Timeout);

        Assert.False(vm.BulkDeletePanelOpen);
        Assert.Null(vm.BulkPrecheck);
        Assert.Equal([secondId], vm.SelectedIds);
        Assert.True(vm.DeleteOptionsTouched);
        Assert.False(vm.DeleteFromDownloader);
        Assert.Null(vm.BulkPrecheck);
        Assert.NotNull(await harness.GetTaskAsync(secondId));
        Assert.True(harness.Store.Torrents.ContainsKey(secondHash));
        Assert.Empty(harness.Store.DeleteCalls);
    }

    [Fact]
    public async Task PrepareBulkDelete_LeavingBatchModeWhilePending_DiscardsLateResult()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        var       taskId  = await harness.CreateUploadAsync(TestTorrentBytes.Create("Page Exit - 01"));
        var       vm      = CreateViewModel(harness);
        await vm.LoadAsync();
        vm.ToggleBatchMode();
        vm.ToggleSelected(taskId);
        var (started, release) = InstallFindGate(harness.Factory, "Page Exit - 01");

        var prepare = vm.PrepareBulkDeleteAsync();
        await started.Task.WaitAsync(Timeout);
        vm.ToggleBatchMode();
        release.TrySetResult();
        await prepare.WaitAsync(Timeout);

        Assert.False(vm.BulkDeletePanelOpen);
        Assert.Null(vm.BulkPrecheck);
        Assert.False(vm.BatchMode);
        Assert.NotNull(await harness.GetTaskAsync(taskId));
    }

    [Fact]
    public async Task PrepareBulkDelete_CancelWhilePrecheckPending_DiscardsLateResult()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        var       taskId  = await harness.CreateUploadAsync(TestTorrentBytes.Create("Page Cancel - 01"));
        var       vm      = CreateViewModel(harness);
        await vm.LoadAsync();
        vm.ToggleBatchMode();
        vm.ToggleSelected(taskId);
        var (started, release) = InstallFindGate(harness.Factory, "Page Cancel - 01");

        var prepare = vm.PrepareBulkDeleteAsync();
        await started.Task.WaitAsync(Timeout);
        vm.CancelBulkDelete();
        release.TrySetResult();
        await prepare.WaitAsync(Timeout);

        Assert.False(vm.BulkDeletePanelOpen);
        Assert.Null(vm.BulkPrecheck);
        Assert.NotNull(await harness.GetTaskAsync(taskId));
    }

    [Fact]
    public async Task ConfirmBulkDelete_UsesImmutablePrecheckSelection()
    {
        using var harness  = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        var       firstId  = await harness.CreateUploadAsync(TestTorrentBytes.Create("Page Confirm A - 01"));
        var       secondId = await harness.CreateUploadAsync(TestTorrentBytes.Create("Page Confirm B - 01"));
        await harness.ReconcileAsync();
        var firstHash  = TestTorrentBytes.InfoHashOf("Page Confirm A - 01");
        var secondHash = TestTorrentBytes.InfoHashOf("Page Confirm B - 01");
        var vm         = CreateViewModel(harness);
        await vm.LoadAsync();
        vm.ToggleBatchMode();
        vm.ToggleSelected(firstId);
        var (started, release) = InstallFindGate(harness.Factory, "Page Confirm A - 01");
        var prepare = vm.PrepareBulkDeleteAsync();
        await started.Task.WaitAsync(Timeout);
        release.TrySetResult();
        await prepare.WaitAsync(Timeout);
        // 模拟确认面板打开后其他 UI 状态改动了选择集合；执行仍必须使用预检时不可变快照。
        ((HashSet<Guid>)vm.SelectedIds).Clear();
        ((HashSet<Guid>)vm.SelectedIds).Add(secondId);

        await vm.ConfirmBulkDeleteAsync().WaitAsync(Timeout);

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.GetTaskAsync(firstId));
        Assert.NotNull(await harness.GetTaskAsync(secondId));
        Assert.False(harness.Store.Torrents.ContainsKey(firstHash));
        Assert.True(harness.Store.Torrents.ContainsKey(secondHash));
        Assert.Contains(harness.Store.DeleteCalls, call => call.Hash       == firstHash);
        Assert.DoesNotContain(harness.Store.DeleteCalls, call => call.Hash == secondHash);
    }

    [Fact]
    public async Task PrepareDelete_UserChoiceAndReopenedTargetAreNotOverwrittenByLatePrecheck()
    {
        using var harness  = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        var       firstId  = await harness.CreateUploadAsync(TestTorrentBytes.Create("Page Delete A - 01"));
        var       secondId = await harness.CreateUploadAsync(TestTorrentBytes.Create("Page Delete B - 01"));
        await harness.ReconcileAsync();
        var vm = CreateViewModel(harness);
        await vm.LoadAsync();
        var first  = vm.Tasks.Single(task => task.Id == firstId);
        var second = vm.Tasks.Single(task => task.Id == secondId);
        var (started, release) = InstallFindGate(harness.Factory, "Page Delete A - 01");

        var preparingFirst = vm.PrepareDeleteAsync(first);
        await started.Task.WaitAsync(Timeout);
        vm.DeleteFromDownloader = false;
        vm.CancelDelete();
        var preparingSecond = vm.PrepareDeleteAsync(second);
        release.TrySetResult();
        await Task.WhenAll(preparingFirst, preparingSecond).WaitAsync(Timeout);

        Assert.Equal(secondId, vm.DeleteTarget?.Id);
        Assert.True(vm.DeleteFromDownloader);
        Assert.True(vm.TorrentInDownloader);
        Assert.NotNull(await harness.GetTaskAsync(firstId));
        Assert.NotNull(await harness.GetTaskAsync(secondId));
    }

    [Fact]
    public async Task PrepareDelete_SameTargetLatePrecheckPreservesExplicitUserChoice()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        var       taskId  = await harness.CreateUploadAsync(TestTorrentBytes.Create("Page Same - 01"));
        await harness.ReconcileAsync();
        var vm = CreateViewModel(harness);
        await vm.LoadAsync();
        var target = vm.Tasks.Single(task => task.Id == taskId);
        var (started, release) = InstallFindGate(harness.Factory, "Page Same - 01");

        var preparing = vm.PrepareDeleteAsync(target);
        await started.Task.WaitAsync(Timeout);
        vm.DeleteFromDownloader = true;
        vm.DeleteFromDownloader = false;
        release.TrySetResult();
        await preparing.WaitAsync(Timeout);

        Assert.Equal(taskId, vm.DeleteTarget?.Id);
        Assert.False(vm.DeleteFromDownloader);
        Assert.True(vm.TorrentInDownloader);
        await vm.DeleteAsync(taskId).WaitAsync(Timeout);
        Assert.Empty(harness.Store.DeleteCalls);
        Assert.True(harness.Store.Torrents.ContainsKey(TestTorrentBytes.InfoHashOf("Page Same - 01")));
    }

    [Fact]
    public async Task SelectAll_OperatesOnVisibleViewportOnly_AndKeepsOffscreenSelection()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        await DownloadTaskListTestSeed.SeedAsync(harness,
                                                 Enumerable.Range(0, 101)
                                                           .Select(index =>
                                                                       DownloadTaskListTestSeed
                                                                          .NewTask($"Sel - {index:0000}",
                                                                                    DownloadTaskListTestSeed
                                                                                       .At(index))));
        var vm = CreateViewModel(harness);
        vm.OverscanCount = 5;
        await vm.LoadAsync();
        await vm.SetViewportAsync(0, 20);
        Assert.Multiple(() => Assert.Equal(101, vm.TotalCount),
                        () => Assert.Equal(20, vm.VisibleTaskIds.Count),
                        () => Assert.Equal(25, vm.Tasks.Count));

        vm.ToggleBatchMode();
        vm.ToggleSelectAll();
        // 仅勾选视口内的 20 行，不含 5 行缓冲区。
        Assert.Equal(20, vm.SelectedCount);
        Assert.True(vm.AllSelected);

        await vm.SetViewportAsync(100, 10);
        Assert.Single(vm.VisibleTaskIds);
        Assert.False(vm.AllSelected);
        vm.ToggleSelectAll();
        Assert.Multiple(() => Assert.True(vm.AllSelected), () => Assert.Equal(21, vm.SelectedCount));

        vm.ToggleSelectAll();
        Assert.Multiple(() => Assert.False(vm.AllSelected), () => Assert.Equal(20, vm.SelectedCount));

        await vm.SetViewportAsync(0, 20);
        Assert.True(vm.AllSelected);
        vm.ToggleSelectAll();
        Assert.Equal(0, vm.SelectedCount);
    }

    [Fact]
    public async Task SelectAll_WithActiveFilters_OnlyTogglesVisibleTasks()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        var failedTasks = new[]
        {
            DownloadTaskListTestSeed.NewTask("Sel - 失败甲", DownloadTaskListTestSeed.At(-2),
                                             DownloadTaskStatus.Failed),
            DownloadTaskListTestSeed.NewTask("Sel - 失败乙", DownloadTaskListTestSeed.At(-1),
                                             DownloadTaskStatus.Failed)
        };
        await DownloadTaskListTestSeed.SeedAsync(harness,
                                                 Enumerable.Range(0, 100)
                                                           .Select(index => DownloadTaskListTestSeed.NewTask(
                                                                        $"Sel - {index:0000}",
                                                                        DownloadTaskListTestSeed.At(index)))
                                                           .Concat(failedTasks));
        var vm = CreateViewModel(harness);
        await vm.LoadAsync();
        await vm.SetViewportAsync(0, 100);
        Assert.Equal(102, vm.TotalCount);

        vm.ToggleBatchMode();
        vm.ToggleSelectAll();
        Assert.Equal(100, vm.SelectedCount);

        await vm.ToggleStatusFilterAsync(DownloadStatusFilterGroup.Completed);
        Assert.Multiple(() => Assert.Equal(2, vm.TotalCount), () => Assert.Equal(2, vm.Tasks.Count));
        vm.ToggleSelectAll();
        Assert.Equal(102, vm.SelectedCount);

        await vm.ClearFiltersAsync();
        Assert.Multiple(() => Assert.Equal(102, vm.TotalCount),
                        () => Assert.Equal(100, vm.VisibleTaskIds.Count),
                        // 前 100 个完成任务仍在选中集内，表头全选如实反映当前视口。
                        () => Assert.True(vm.AllSelected));
        vm.ToggleSelectAll();
        // 取消全选只移除当前视口的 100 个；筛选隐藏期间选中的 2 个失败任务保留。
        Assert.True(failedTasks.Select(task => task.Id).ToHashSet().SetEquals(vm.SelectedIds));
    }

    [Fact]
    public async Task SearchText_Debounces_ResetsScrollToTop_AndCoversAllHistory()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        // 目标任务是 501 条中最旧的一条：旧的 500 条截断实现会被本用例击穿。
        await DownloadTaskListTestSeed.SeedAsync(harness,
                                                 Enumerable.Range(1, 500)
                                                           .Select(index =>
                                                                       DownloadTaskListTestSeed
                                                                          .NewTask($"Hit - {index:0000}",
                                                                                    DownloadTaskListTestSeed.At(index)))
                                                           .Prepend(DownloadTaskListTestSeed.NewTask("Old - 0001",
                                                                             DownloadTaskListTestSeed.At(0))));
        var vm = CreateViewModel(harness);
        vm.SearchDebounceDelay = TimeSpan.FromMilliseconds(1);
        await vm.LoadAsync();
        Assert.Equal(501, vm.TotalCount);

        // 滚到最末尾：覆盖最新 500 条之外的历史。
        await vm.SetViewportAsync(500, 10);
        Assert.Equal("Old - 0001", Assert.Single(vm.VisibleTaskIds) == vm.Tasks[^1].Id ? vm.Tasks[^1].NamingSnapshot : null);

        await vm.SetViewportAsync(120, 20);
        Assert.Equal(120, vm.VisibleStartIndex);

        vm.SearchText = "Old - 0001";
        await WaitForFilterAsync(vm, () => vm.TotalCount == 1);
        Assert.Multiple(() => Assert.Equal(0, vm.VisibleStartIndex),
                        () => Assert.Equal(0, vm.ConsumePendingScrollTopPx()),
                        () => Assert.Equal(1, vm.TotalCount),
                        () => Assert.Equal("Old - 0001", Assert.Single(vm.Tasks).NamingSnapshot));

        vm.SearchText = "   ";
        await WaitForFilterAsync(vm, () => vm.TotalCount == 501);
        Assert.Equal(0, vm.VisibleStartIndex);
    }

    [Fact]
    public async Task RefreshFallback_ClampsOutOfRangeViewportWhenTailTasksDeleted()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        var tasks = Enumerable.Range(0, 101)
                              .Select(index => DownloadTaskListTestSeed.NewTask($"Clamp - {index:0000}",
                                                                                    DownloadTaskListTestSeed.At(index)))
                              .ToList();
        await DownloadTaskListTestSeed.SeedAsync(harness, tasks);
        var vm = CreateViewModel(harness);
        await vm.LoadAsync();
        await vm.SetViewportAsync(100, 20);
        Assert.Multiple(() => Assert.Equal(100, vm.VisibleStartIndex), () => Assert.Single(vm.VisibleTaskIds));

        // 删掉最后 20 条后原视口起点越界：刷新时钳制回有效末尾。
        await using (var db = await harness.CreateDbContextAsync())
        {
            var removedIds = vm.OrderedTaskIds.Skip(81).ToArray();
            var toRemove   = await db.DownloadTasks.Where(task => removedIds.Contains(task.Id)).ToListAsync();
            db.DownloadTasks.RemoveRange(toRemove);
            await db.SaveChangesAsync();
        }

        await vm.RefreshFallbackAsync();
        Assert.Multiple(() => Assert.Equal(81, vm.TotalCount),
                        () => Assert.Equal(80, vm.VisibleStartIndex),
                        () => Assert.Single(vm.VisibleTaskIds));
    }

    [Fact]
    public async Task ReverifyAsync_UnconfirmedTask_ReloadsResetIntentAndReportsSuccess()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        var task = DownloadTaskListTestSeed.NewTask("Page Reverify OK", DownloadTaskListTestSeed.At(0),
                                                    DownloadTaskStatus.Paused,
                                                    verificationIntent : new DownloadVerificationIntent
                                                    {
                                                        CreatedAtUtc = DownloadTaskListTestSeed.Base,
                                                        Step         = DownloadVerificationStep.Unconfirmed
                                                    }.ToJson());
        await DownloadTaskListTestSeed.SeedAsync(harness, [task]);
        var vm = CreateViewModel(harness);
        await vm.LoadAsync();

        await vm.ReverifyAsync(task.Id).WaitAsync(Timeout);

        Assert.False(vm.Busy);
        Assert.True(vm.Succeeded);
        Assert.Null(vm.Message);
        var reloaded = await harness.GetTaskAsync(task.Id);
        Assert.Equal(DownloadTaskStatus.Downloading, reloaded.Status);
        Assert.Equal(DownloadVerificationStep.Requested,
                     DownloadVerificationIntent.FromJson(reloaded.VerificationIntent)!.Step);
    }

    [Fact]
    public async Task ReverifyAsync_RejectedTask_ShowsServiceErrorAndClearsBusy()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        var       taskId  = await harness.CreateUploadAsync(TestTorrentBytes.Create("Page Reverify Error - 01"));
        var       vm      = CreateViewModel(harness);
        await vm.LoadAsync();

        await vm.ReverifyAsync(taskId).WaitAsync(Timeout);

        Assert.False(vm.Busy);
        Assert.False(vm.Succeeded);
        Assert.Equal("只有校验未确认的任务可以重新校验。", vm.Message);
        Assert.Equal(DownloadTaskStatus.PendingSubmit, (await harness.GetTaskAsync(taskId)).Status);
    }

    [Fact]
    public async Task StatusFilter_ShowsOnlyExistingStatuses_AndNewStatusDefaultsToChecked()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        await DownloadTaskListTestSeed.SeedAsync(harness,
        [
            DownloadTaskListTestSeed.NewTask("Filter - 完成", DownloadTaskListTestSeed.At(0)),
            DownloadTaskListTestSeed.NewTask("Filter - 失败", DownloadTaskListTestSeed.At(1),
                                             DownloadTaskStatus.Failed)
        ]);
        var vm = CreateViewModel(harness);
        await vm.LoadAsync();
        Assert.Multiple(() => Assert.Empty(vm.ExcludedStatusGroups),
                        () => Assert.Equal(2, vm.AvailableStatusGroups.Count),
                        () => Assert.Equal(2, vm.CheckedStatusCount),
                        () => Assert.False(vm.StatusFilterActive),
                        () => Assert.False(vm.HasActiveFilters),
                        () => Assert.Equal(2, vm.TotalCount));

        // 只取消一个状态：其余分组保持勾选，等于排除该状态，不必把其他分组全勾上。
        await vm.ToggleStatusFilterAsync(DownloadStatusFilterGroup.Failed);
        Assert.Multiple(() => Assert.True(vm.StatusFilterActive),
                        () => Assert.Equal(1, vm.CheckedStatusCount),
                        () => Assert.Equal(2, vm.AvailableStatusGroups.Count),
                        () => Assert.True(vm.HasActiveFilters),
                        () => Assert.Equal(1, vm.TotalCount),
                        () => Assert.Equal("Filter - 完成", Assert.Single(vm.Tasks).NamingSnapshot));

        // 全不勾选把当前可见状态全部加入排除集合，列表清空。
        await vm.DeselectAllStatusesAsync();
        Assert.Multiple(() => Assert.Empty(vm.Tasks),
                        () => Assert.Equal(0, vm.TotalCount),
                        () => Assert.Equal(0, vm.CheckedStatusCount),
                        () => Assert.True(vm.HasActiveFilters));

        // 出现一个此前不存在的新状态：不在排除集合里，天然默认勾选并显示。
        await DownloadTaskListTestSeed.SeedAsync(harness,
        [
            DownloadTaskListTestSeed.NewTask("Filter - 新下载中", DownloadTaskListTestSeed.At(2),
                                             DownloadTaskStatus.Downloading)
        ]);
        await vm.RefreshFallbackAsync();
        Assert.Multiple(() => Assert.Equal(3, vm.AvailableStatusGroups.Count),
                        () => Assert.True(vm.IsStatusChecked(DownloadStatusFilterGroup.Downloading)),
                        () => Assert.Equal(1, vm.CheckedStatusCount),
                        () => Assert.Equal("Filter - 新下载中", Assert.Single(vm.Tasks).NamingSnapshot));

        await vm.SelectAllStatusesAsync();
        Assert.Multiple(() => Assert.Equal(3, vm.TotalCount),
                        () => Assert.Empty(vm.ExcludedStatusGroups),
                        () => Assert.False(vm.HasActiveFilters));
    }

    [Fact]
    public async Task StatusFilter_PersistsAcrossPageReload_WhileOtherDimensionsStaySessionOnly()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        await DownloadTaskListTestSeed.SeedAsync(harness, [
            DownloadTaskListTestSeed.NewTask("Reload - 完成", DownloadTaskListTestSeed.At(0),
                                             ingredients : DownloadTaskListTestSeed.Ingredients("LoliHouse", "简"),
                                             siteSource : "mikan"),
            DownloadTaskListTestSeed.NewTask("Reload - 失败", DownloadTaskListTestSeed.At(1),
                                             DownloadTaskStatus.Failed,
                                             ingredients : DownloadTaskListTestSeed.Ingredients("VCB-Studio", "繁"),
                                             siteSource : "byrbt")
        ]);
        var first = CreateViewModel(harness);
        await first.LoadAsync();
        await first.ToggleStatusFilterAsync(DownloadStatusFilterGroup.Completed);
        await first.ToggleSiteSourceFilterAsync("byrbt");
        Assert.Equal(0, first.TotalCount);

        // 刷新页面：仅恢复状态排除（隐藏 Completed），来源/语言/字幕组回到默认全选。
        var reloaded = CreateViewModel(harness);
        await reloaded.LoadAsync();
        Assert.Multiple(() => Assert.True(reloaded.ExcludedStatusGroups.SetEquals([DownloadStatusFilterGroup.Completed])),
                        () => Assert.Empty(reloaded.ExcludedSiteSources),
                        () => Assert.True(reloaded.StatusFilterActive),
                        () => Assert.False(reloaded.SiteSourceFilterActive),
                        () => Assert.Equal("Reload - 失败", Assert.Single(reloaded.Tasks).NamingSnapshot));

        // 全不勾选后刷新：当前存在的两个状态均保持未勾选。
        await reloaded.DeselectAllStatusesAsync();
        var emptyReload = CreateViewModel(harness);
        await emptyReload.LoadAsync();
        Assert.Multiple(() => Assert.Equal(0, emptyReload.CheckedStatusCount),
                        () => Assert.True(emptyReload.StatusFilterActive),
                        () => Assert.Equal(0, emptyReload.TotalCount));

        // 清除筛选写回空排除集合：再次刷新回到全部任务。
        await emptyReload.ClearFiltersAsync();
        var cleared = CreateViewModel(harness);
        await cleared.LoadAsync();
        Assert.Multiple(() => Assert.Empty(cleared.ExcludedStatusGroups),
                        () => Assert.False(cleared.StatusFilterActive),
                        () => Assert.Equal(2, cleared.TotalCount));
    }

    [Fact]
    public async Task HiddenPersistedExclusionWithZeroMatches_DoesNotShowActiveFilter_UntilMatchingTaskAppears()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        var settingStore =
            (MemoryApplicationSettingStore)harness.Provider.GetRequiredService<IApplicationSettingStore>();
        await new DownloadTaskFilterStore(settingStore).SaveExcludedStatusGroupsAsync(
            new HashSet<DownloadStatusFilterGroup> { DownloadStatusFilterGroup.Replaced });
        await DownloadTaskListTestSeed.SeedAsync(harness,
        [
            DownloadTaskListTestSeed.NewTask("Active - 完成", DownloadTaskListTestSeed.At(0))
        ]);
        var vm = CreateViewModel(harness);
        await vm.LoadAsync();

        // 当前库里没有「已替换」任务：面板只显示「已完成」，按钮不误报收窄，也不显示清除筛选。
        Assert.Multiple(() => Assert.Single(vm.AvailableStatusGroups),
                        () => Assert.False(vm.StatusFilterActive),
                        () => Assert.False(vm.HasActiveFilters),
                        () => Assert.Equal(1, vm.TotalCount));

        // 之后出现「已替换」任务：按全局表记忆保持未勾选，面板显示并高亮按钮。
        await DownloadTaskListTestSeed.SeedAsync(harness,
        [
            DownloadTaskListTestSeed.NewTask("Active - 已替换", DownloadTaskListTestSeed.At(1),
                                             DownloadTaskStatus.Replaced)
        ]);
        await vm.RefreshFallbackAsync();
        Assert.Multiple(() => Assert.Equal(2, vm.AvailableStatusGroups.Count),
                        () => Assert.False(vm.IsStatusChecked(DownloadStatusFilterGroup.Replaced)),
                        () => Assert.Equal(1, vm.CheckedStatusCount),
                        () => Assert.True(vm.StatusFilterActive),
                        () => Assert.True(vm.HasActiveFilters),
                        () => Assert.Equal(1, vm.TotalCount));
    }

    [Fact]
    public async Task OverlappingExclusionsHidingAllTasks_StillReportHasActiveFilters()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        await DownloadTaskListTestSeed.SeedAsync(harness,
        [
            DownloadTaskListTestSeed.NewTask("Overlap - 唯一", DownloadTaskListTestSeed.At(0),
                                             DownloadTaskStatus.Replaced,
                                             siteSource : "byrbt")
        ]);
        var vm = CreateViewModel(harness);
        await vm.LoadAsync();

        await vm.ToggleStatusFilterAsync(DownloadStatusFilterGroup.Replaced);
        await vm.ToggleSiteSourceFilterAsync("byrbt");

        Assert.Multiple(() => Assert.Equal(0, vm.TotalCount),
                        () => Assert.Equal(1, vm.UnfilteredTotalCount),
                        () => Assert.True(vm.HasActiveFilters));

        await vm.ClearFiltersAsync();
        Assert.Multiple(() => Assert.Equal(1, vm.TotalCount),
                        () => Assert.False(vm.HasActiveFilters));
    }

    [Fact]
    public async Task StatusFilter_StoreFailureKeepsCurrentSelectionAndListing()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        await DownloadTaskListTestSeed.SeedAsync(harness, [
            DownloadTaskListTestSeed.NewTask("Broken - 完成", DownloadTaskListTestSeed.At(0)),
            DownloadTaskListTestSeed.NewTask("Broken - 失败", DownloadTaskListTestSeed.At(1),
                                             DownloadTaskStatus.Failed)
        ]);
        var settingStore =
            (MemoryApplicationSettingStore)harness.Provider.GetRequiredService<IApplicationSettingStore>();
        var vm = CreateViewModel(harness);
        await vm.LoadAsync();
        settingStore.ThrowOnSet = new InvalidOperationException("模拟设置存储故障。");

        await vm.ToggleStatusFilterAsync(DownloadStatusFilterGroup.Failed);

        Assert.Multiple(() => Assert.True(vm.StatusFilterActive),
                        () => Assert.Equal("Broken - 完成", Assert.Single(vm.Tasks).NamingSnapshot));
    }

    [Fact]
    public async Task StatusFilter_ToggleWhileStoredFilterInFlight_KeepsUserSelection()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        await DownloadTaskListTestSeed.SeedAsync(harness, [
            DownloadTaskListTestSeed.NewTask("Race - 完成", DownloadTaskListTestSeed.At(0)),
            DownloadTaskListTestSeed.NewTask("Race - 失败", DownloadTaskListTestSeed.At(1), DownloadTaskStatus.Failed)
        ]);
        var settingStore =
            (MemoryApplicationSettingStore)harness.Provider.GetRequiredService<IApplicationSettingStore>();
        await new DownloadTaskFilterStore(settingStore).SaveExcludedStatusGroupsAsync(
            new HashSet<DownloadStatusFilterGroup> { DownloadStatusFilterGroup.Failed });
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        settingStore.GetGate = gate.Task;
        var vm        = CreateViewModel(harness);
        var firstLoad = vm.LoadAsync();

        // 已保存筛选的读取还在途时用户改了勾选：慢请求晚到不得把新选择覆盖回旧值。
        await vm.SetExcludedStatusGroupsAsync([DownloadStatusFilterGroup.Completed]);
        gate.SetResult();
        await firstLoad.WaitAsync(Timeout);

        Assert.Multiple(() => Assert.True(vm.ExcludedStatusGroups.SetEquals([DownloadStatusFilterGroup.Completed])),
                        () => Assert.Equal("Race - 失败", Assert.Single(vm.Tasks).NamingSnapshot));
    }

    [Fact]
    public async Task StatusFilter_ConcurrentLoadsWhileStoredFilterInFlight_UseRestoredSelection()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        await DownloadTaskListTestSeed.SeedAsync(harness, [
            DownloadTaskListTestSeed.NewTask("Load - 完成", DownloadTaskListTestSeed.At(0)),
            DownloadTaskListTestSeed.NewTask("Load - 失败", DownloadTaskListTestSeed.At(1), DownloadTaskStatus.Failed)
        ]);
        var settingStore =
            (MemoryApplicationSettingStore)harness.Provider.GetRequiredService<IApplicationSettingStore>();
        await new DownloadTaskFilterStore(settingStore).SaveExcludedStatusGroupsAsync(
            new HashSet<DownloadStatusFilterGroup> { DownloadStatusFilterGroup.Completed });
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        settingStore.GetGate = gate.Task;
        var vm = CreateViewModel(harness);

        // 首次加载还在读已保存筛选时，上传完成会再触发一次加载：两次都必须等到恢复完成再查询，
        // 后到的加载不能把“读取已开始”当成“已恢复”，用默认全选先查一遍。
        var firstLoad  = vm.LoadAsync();
        var secondLoad = vm.LoadAsync();
        gate.SetResult();
        await Task.WhenAll(firstLoad, secondLoad).WaitAsync(Timeout);

        Assert.Multiple(() => Assert.True(vm.ExcludedStatusGroups.SetEquals([DownloadStatusFilterGroup.Completed])),
                        () => Assert.Equal("Load - 失败", Assert.Single(vm.Tasks).NamingSnapshot));
    }

    [Fact]
    public async Task StatusFilter_ConsecutiveToggles_WriteSelectionsInOrder()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        await DownloadTaskListTestSeed.SeedAsync(harness, [
            DownloadTaskListTestSeed.NewTask("Order - 完成", DownloadTaskListTestSeed.At(0)),
            DownloadTaskListTestSeed.NewTask("Order - 失败", DownloadTaskListTestSeed.At(1), DownloadTaskStatus.Failed)
        ]);
        var settingStore =
            (MemoryApplicationSettingStore)harness.Provider.GetRequiredService<IApplicationSettingStore>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        settingStore.SetGates[DownloadTaskFilterStore.ExcludedStatusGroupsKey] = (1, release.Task);
        var vm = CreateViewModel(harness);
        await vm.LoadAsync();

        // 第一次写入未完成时继续勾选：第二次保存必须排在后面，较早的选择不能晚于较新的选择落库。
        var first  = vm.SetExcludedStatusGroupsAsync([DownloadStatusFilterGroup.Failed]);
        var second = vm.SetExcludedStatusGroupsAsync([DownloadStatusFilterGroup.Lost]);
        release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(Timeout);

        var writes = settingStore.SetValues
                                 .Where(entry => entry.Key == DownloadTaskFilterStore.ExcludedStatusGroupsKey)
                                 .Select(entry => entry.Value).ToArray();
        Assert.Multiple(() => Assert.Equal(2, writes.Length),
                        () => Assert.Contains("Failed", writes[0]),
                        () => Assert.Contains("Lost", writes[1]));
    }

    [Fact]
    public async Task Sort_PersistsAcrossPageReload()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        await DownloadTaskListTestSeed.SeedAsync(harness, [
            DownloadTaskListTestSeed.NewTask("Sort - 早", DownloadTaskListTestSeed.At(0)),
            DownloadTaskListTestSeed.NewTask("Sort - 晚", DownloadTaskListTestSeed.At(1))
        ]);
        var first = CreateViewModel(harness);
        await first.LoadAsync();
        await first.SortByColumnAsync(DownloadTaskSortColumn.CreatedAt);
        Assert.Multiple(() => Assert.Equal(DownloadTaskSortColumn.CreatedAt, first.SortColumn),
                        () => Assert.True(first.SortDescending),
                        () => Assert.Equal("Sort - 晚", first.Tasks[0].NamingSnapshot));

        // 刷新页面 = 新页面状态重新加载：恢复已保存的排序列与降序方向。
        var reloaded = CreateViewModel(harness);
        await reloaded.LoadAsync();
        Assert.Multiple(() => Assert.Equal(DownloadTaskSortColumn.CreatedAt, reloaded.SortColumn),
                        () => Assert.True(reloaded.SortDescending),
                        () => Assert.Equal("Sort - 晚", reloaded.Tasks[0].NamingSnapshot));

        // 再次点击同列切为升序：刷新后同样恢复升序。
        await reloaded.SortByColumnAsync(DownloadTaskSortColumn.CreatedAt);
        var ascReloaded = CreateViewModel(harness);
        await ascReloaded.LoadAsync();
        Assert.Multiple(() => Assert.Equal(DownloadTaskSortColumn.CreatedAt, ascReloaded.SortColumn),
                        () => Assert.False(ascReloaded.SortDescending),
                        () => Assert.Equal("Sort - 早", ascReloaded.Tasks[0].NamingSnapshot));
    }

    [Fact]
    public async Task Sort_StoreFailureKeepsCurrentSortAndListing()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        await DownloadTaskListTestSeed.SeedAsync(harness, [
            DownloadTaskListTestSeed.NewTask("SortFail - 早", DownloadTaskListTestSeed.At(0)),
            DownloadTaskListTestSeed.NewTask("SortFail - 晚", DownloadTaskListTestSeed.At(1))
        ]);
        var settingStore =
            (MemoryApplicationSettingStore)harness.Provider.GetRequiredService<IApplicationSettingStore>();
        var vm = CreateViewModel(harness);
        await vm.LoadAsync();
        settingStore.ThrowOnSet = new InvalidOperationException("模拟设置存储故障。");

        await vm.SortByColumnAsync(DownloadTaskSortColumn.CreatedAt);

        Assert.Multiple(() => Assert.Equal(DownloadTaskSortColumn.CreatedAt, vm.SortColumn),
                        () => Assert.True(vm.SortDescending),
                        () => Assert.Equal("SortFail - 晚", vm.Tasks[0].NamingSnapshot));
    }

    [Fact]
    public async Task Sort_ChangeWhileStoredSortInFlight_KeepsUserSelection()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        await DownloadTaskListTestSeed.SeedAsync(harness, [
            DownloadTaskListTestSeed.NewTask("SortRace - 早", DownloadTaskListTestSeed.At(0)),
            DownloadTaskListTestSeed.NewTask("SortRace - 晚", DownloadTaskListTestSeed.At(1))
        ]);
        var settingStore =
            (MemoryApplicationSettingStore)harness.Provider.GetRequiredService<IApplicationSettingStore>();
        await new DownloadTaskFilterStore(settingStore)
            .SaveSortAsync(new DownloadTaskSortPreference(DownloadTaskSortColumn.Version, true));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        settingStore.GetGate = gate.Task;
        var vm        = CreateViewModel(harness);
        var firstLoad = vm.LoadAsync();

        // 已保存排序读取在途时用户点击了新列：慢请求晚到不得把新选择覆盖回旧值。
        await vm.SortByColumnAsync(DownloadTaskSortColumn.CreatedAt);
        gate.SetResult();
        await firstLoad.WaitAsync(Timeout);

        Assert.Multiple(() => Assert.Equal(DownloadTaskSortColumn.CreatedAt, vm.SortColumn),
                        () => Assert.True(vm.SortDescending),
                        () => Assert.Equal("SortRace - 晚", vm.Tasks[0].NamingSnapshot));
    }

    [Fact]
    public async Task Sort_ConsecutiveClicks_WritePreferencesInOrder()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        await DownloadTaskListTestSeed.SeedAsync(harness, [
            DownloadTaskListTestSeed.NewTask("SortOrder - 早", DownloadTaskListTestSeed.At(0)),
            DownloadTaskListTestSeed.NewTask("SortOrder - 晚", DownloadTaskListTestSeed.At(1))
        ]);
        var settingStore =
            (MemoryApplicationSettingStore)harness.Provider.GetRequiredService<IApplicationSettingStore>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        settingStore.SetGates[DownloadTaskFilterStore.SortKey] = (1, release.Task);
        var vm = CreateViewModel(harness);
        await vm.LoadAsync();

        var first  = vm.SortByColumnAsync(DownloadTaskSortColumn.CreatedAt);
        var second = vm.SortByColumnAsync(DownloadTaskSortColumn.Episode);
        release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(Timeout);

        var writes = settingStore.SetValues.Where(entry => entry.Key == DownloadTaskFilterStore.SortKey)
                                 .Select(entry => entry.Value).ToArray();
        Assert.Multiple(() => Assert.Equal(2, writes.Length),
                        () => Assert.Contains("CreatedAt", writes[0]),
                        () => Assert.Contains("Episode", writes[1]));
    }

    [Fact]
    public async Task MissingTorrentTask_LostFilterIncludesIt_AndNoDuplicateCountWhenCompletedAlsoSelected()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        var       missing = DownloadTaskListTestSeed.NewTask("Page Missing", DownloadTaskListTestSeed.At(0));
        missing.TorrentMissingAtUtc = DownloadTaskListTestSeed.At(1);
        var ordinary = DownloadTaskListTestSeed.NewTask("Page Ordinary", DownloadTaskListTestSeed.At(2));
        await DownloadTaskListTestSeed.SeedAsync(harness, [missing, ordinary]);
        var vm = CreateViewModel(harness);
        await vm.LoadAsync();

        // 缺种任务保留 Completed，但必须能只保留「丢失」找到；普通完成任务不混入。
        await vm.SetExcludedStatusGroupsAsync([DownloadStatusFilterGroup.Completed]);
        Assert.Multiple(() => Assert.Equal(1, vm.TotalCount),
                        () => Assert.Equal(missing.Id, Assert.Single(vm.Tasks).Id));

        // 同一任务同时命中 Completed 与 Lost 两个分支，列表与总数都只能算一次。
        await vm.SetExcludedStatusGroupsAsync([DownloadStatusFilterGroup.Lost]);
        Assert.Equal(2, vm.TotalCount);

        await vm.SetExcludedStatusGroupsAsync([]);
        Assert.Multiple(() => Assert.Equal(2, vm.TotalCount),
                        () => Assert.Equal(2, vm.Tasks.Count),
                        () => Assert.Equal(2, vm.Tasks.Select(task => task.Id).Distinct().Count()),
                        () => Assert.Contains(vm.Tasks, task => task.Id == missing.Id && task.IsTorrentMissing));
    }

    [Fact]
    public async Task PreviewFileAsync_TorrentMissing_UsesFixedMessage()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        var       taskId  = Guid.NewGuid();
        var fileService = new StubFileService
        {
            FilesView = new DownloadTaskFilesView(taskId, "/downloads",
            [
                new DownloadFileView(0, "01.mkv", "01.mkv", DownloadFileKind.Anime, "测试", 1, null, null,
                                     1024, true, null, null, null, null)
            ]),
            PreviewException = new TorrentMissingException()
        };
        var vm = CreateViewModel(harness, fileService);

        await vm.LoadFilesAsync(taskId);
        vm.BeginFileEdit(taskId, 0);
        await vm.PreviewFileAsync(taskId, 0);

        var state = vm.FileState(taskId);
        Assert.Multiple(() => Assert.Equal("qBittorrent 中已找不到该种子", state.Error),
                        () => Assert.Null(state.Drafts[0].Preview),
                        () => Assert.False(state.Busy));
    }

    [Fact]
    public async Task RedownloadAsync_CompletedWithMissingTorrent_ResubmitsKeepsHistoryAndRefreshes()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        var       task    = DownloadTaskListTestSeed.NewTask("Page Redownload", DownloadTaskListTestSeed.At(0));
        task.CompletedAtUtc      = DownloadTaskListTestSeed.At(1);
        task.TorrentMissingAtUtc = DownloadTaskListTestSeed.At(2);
        await DownloadTaskListTestSeed.SeedAsync(harness, [task]);
        var vm = CreateViewModel(harness);
        await vm.LoadAsync();
        Assert.True(vm.Tasks.Single().IsTorrentMissing);

        await vm.RedownloadAsync(task.Id).WaitAsync(Timeout);

        Assert.Multiple(() => Assert.False(vm.Busy),
                        () => Assert.True(vm.Succeeded),
                        () => Assert.Null(vm.Message),
                        () => Assert.False(vm.Tasks.Single().IsTorrentMissing));
        var reloaded = await harness.GetTaskAsync(task.Id);
        Assert.Multiple(() => Assert.Equal(DownloadTaskStatus.PendingSubmit, reloaded.Status),
                        () => Assert.Equal(DownloadTaskListTestSeed.At(1), reloaded.CompletedAtUtc),
                        () => Assert.Null(reloaded.TorrentMissingAtUtc));
    }

    [Fact]
    public async Task MoveSelectionAsync_StepsAcrossOrderedTasksAndClampsAtBoundaries()
    {
        using var harness = await DownloadServiceTests.CreateHarnessForPageTestsAsync();
        await DownloadTaskListTestSeed.SeedAsync(harness,
        [
            DownloadTaskListTestSeed.NewTask("KeyNav - A", DownloadTaskListTestSeed.At(0)),
            DownloadTaskListTestSeed.NewTask("KeyNav - B", DownloadTaskListTestSeed.At(1)),
            DownloadTaskListTestSeed.NewTask("KeyNav - C", DownloadTaskListTestSeed.At(2))
        ]);
        var vm = CreateViewModel(harness);
        await vm.LoadAsync();
        var ids = vm.OrderedTaskIds;

        // 未选中时按下方向键选中首项，继续下移依次选中并停在末项。
        Assert.Equal(0, await vm.MoveSelectionAsync(1));
        Assert.Equal(ids[0], vm.SelectedTaskId);

        Assert.Equal(1, await vm.MoveSelectionAsync(1));
        Assert.Equal(ids[1], vm.SelectedTaskId);

        Assert.Equal(2, await vm.MoveSelectionAsync(1));
        Assert.Equal(ids[2], vm.SelectedTaskId);

        Assert.Equal(2, await vm.MoveSelectionAsync(1));
        Assert.Equal(ids[2], vm.SelectedTaskId);

        // 上移返回前一项，并停在首项；批量模式下忽略键盘选择。
        Assert.Equal(1, await vm.MoveSelectionAsync(-1));
        Assert.Equal(ids[1], vm.SelectedTaskId);

        Assert.Equal(0, await vm.MoveSelectionAsync(-1));
        Assert.Equal(ids[0], vm.SelectedTaskId);

        Assert.Equal(0, await vm.MoveSelectionAsync(-1));
        Assert.Equal(ids[0], vm.SelectedTaskId);

        vm.ToggleBatchMode();
        Assert.Null(await vm.MoveSelectionAsync(1));
        Assert.Equal(ids[0], vm.SelectedTaskId);
    }

    private static async Task WaitForFilterAsync(DownloadTasksPageViewModel vm, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.True(condition(), "等待筛选结果超时。");
    }

    private static DownloadTasksPageViewModel CreateViewModel(DownloadServiceTests.TestHarness harness) =>
        new(harness.Service, harness.Intake,
            new DownloadTaskQueries(harness.Provider.GetRequiredService<
                                        IDbContextFactory<ApplicationDbContext>>()),
            new DownloadTaskFilterStore(harness.Provider.GetRequiredService<IApplicationSettingStore>()),
            NullLogger<DownloadTasksPageViewModel>.Instance);

    private static DownloadTasksPageViewModel CreateViewModel(
        DownloadServiceTests.TestHarness harness, IDownloadFileService fileService) =>
        new(harness.Service, harness.Intake,
            new DownloadTaskQueries(harness.Provider.GetRequiredService<
                                        IDbContextFactory<ApplicationDbContext>>()),
            new DownloadTaskFilterStore(harness.Provider.GetRequiredService<IApplicationSettingStore>()),
            NullLogger<DownloadTasksPageViewModel>.Instance,
            fileService);

    private static (TaskCompletionSource Started, TaskCompletionSource Release) InstallFindGate(
        FakeQbittorrentSessionFactory factory, string targetName)
    {
        var targetHash = TestTorrentBytes.InfoHashOf(targetName);
        var started    = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release    = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hasPaused  = 0;
        factory.SessionConfigurator = session => session.BeforeFindTorrentsAsync = async hashes =>
        {
            if (!hashes.Contains(targetHash, StringComparer.OrdinalIgnoreCase) ||
                Interlocked.Exchange(ref hasPaused, 1) != 0) return;
            started.TrySetResult();
            await release.Task.WaitAsync(Timeout);
        };
        return (started, release);
    }

    private sealed class StubFileService : IDownloadFileService
    {
        public required DownloadTaskFilesView FilesView        { get; init; }
        public          Exception?            PreviewException { get; set; }

        public Task<DownloadTaskFilesView> ListAsync(Guid taskId, CancellationToken cancellationToken = default) =>
            Task.FromResult(FilesView);

        public Task<DownloadTaskFilesView> RefreshAsync(Guid taskId, CancellationToken cancellationToken = default) =>
            Task.FromResult(FilesView);

        public Task<DownloadFilePreview> PreviewAsync(
            Guid taskId, int index, DownloadFileEditRequest request, CancellationToken cancellationToken = default) =>
            PreviewException is null
                ? Task.FromResult(new DownloadFilePreview("原路径", "目标路径", "/downloads", "/downloads", false, null))
                : Task.FromException<DownloadFilePreview>(PreviewException);

        public Task<DownloadTaskFilesView> ApplyAsync(
            Guid taskId, int index, DownloadFileEditRequest request,
            CancellationToken cancellationToken = default, string? expectedFileTemplate = null) =>
            Task.FromResult(FilesView);

        public Task<DownloadTaskFilesView> ObservePendingAsync(
            Guid taskId, CancellationToken cancellationToken = default) =>
            Task.FromResult(FilesView);

        public Task RetryArchiveAsync(Guid taskId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
