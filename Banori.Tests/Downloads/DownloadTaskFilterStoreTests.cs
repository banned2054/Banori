using Banori.Features.Downloads;

namespace Banori.Tests.Downloads;

/// <summary>状态筛选持久化：未保存过按空排除集合（全部勾选），新键直接读写排除集合，旧版已勾选集合自动折算迁移，损坏内容回退空排除集合。</summary>
public sealed class DownloadTaskFilterStoreTests
{
    [Fact]
    public async Task UnstoredFilter_ReadsAsEmptyExclusions()
    {
        var store = new DownloadTaskFilterStore(new MemoryApplicationSettingStore());

        var excluded = await store.GetExcludedStatusGroupsAsync();

        Assert.Empty(excluded);
    }

    [Fact]
    public async Task ExcludedSubsetAndEmpty_RoundTripThroughSettings()
    {
        var settings = new MemoryApplicationSettingStore();
        var store    = new DownloadTaskFilterStore(settings);

        await store.SaveExcludedStatusGroupsAsync(new HashSet<DownloadStatusFilterGroup>
        {
            DownloadStatusFilterGroup.Replaced, DownloadStatusFilterGroup.Failed
        });
        Assert.True((await store.GetExcludedStatusGroupsAsync()).SetEquals(
        [
            DownloadStatusFilterGroup.Replaced, DownloadStatusFilterGroup.Failed
        ]));

        await store.SaveExcludedStatusGroupsAsync(new HashSet<DownloadStatusFilterGroup>());
        Assert.Empty(await store.GetExcludedStatusGroupsAsync());
        Assert.Single(settings.Values);
    }

    [Fact]
    public async Task LegacyIncludedFilter_MigratesToExcludedGroupsUntilNewKeySaved()
    {
        var settings = new MemoryApplicationSettingStore
        {
            Values =
            {
                [DownloadTaskFilterStore.StatusGroupsKey] = ("[\"Completed\",\"Downloading\"]", false)
            }
        };
        var store = new DownloadTaskFilterStore(settings);

        var migrated = await store.GetExcludedStatusGroupsAsync();
        var expected = DownloadStatusFilter.CreateAllGroups();
        expected.ExceptWith([DownloadStatusFilterGroup.Completed, DownloadStatusFilterGroup.Downloading]);
        Assert.True(migrated.SetEquals(expected));

        // 写入新键后以新键为准，不再回读旧键。
        await store.SaveExcludedStatusGroupsAsync(new HashSet<DownloadStatusFilterGroup>
        {
            DownloadStatusFilterGroup.Replaced
        });
        Assert.True((await store.GetExcludedStatusGroupsAsync()).SetEquals([DownloadStatusFilterGroup.Replaced]));
    }

    [Theory]
    [InlineData("不是 JSON")]
    [InlineData("null")]
    [InlineData("[\"RemovedGroup\"]")]
    public async Task UnreadableStoredValue_FallsBackToEmptyExclusions(string stored)
    {
        var settings = new MemoryApplicationSettingStore
        {
            Values =
            {
                [DownloadTaskFilterStore.ExcludedStatusGroupsKey] = (stored, false)
            }
        };

        var excluded = await new DownloadTaskFilterStore(settings).GetExcludedStatusGroupsAsync();

        Assert.Empty(excluded);
    }

    [Fact]
    public async Task UnstoredSort_ReadsAsDefault()
    {
        var store = new DownloadTaskFilterStore(new MemoryApplicationSettingStore());

        var sort = await store.GetSortAsync();

        Assert.Equal(DownloadTaskSortPreference.Default, sort);
    }

    [Fact]
    public async Task SortPreference_RoundTripsThroughSettings()
    {
        var settings = new MemoryApplicationSettingStore();
        var store    = new DownloadTaskFilterStore(settings);

        var createdDesc = new DownloadTaskSortPreference(DownloadTaskSortColumn.CreatedAt, true);
        await store.SaveSortAsync(createdDesc);
        Assert.Equal(createdDesc, await store.GetSortAsync());

        var episodeAsc = new DownloadTaskSortPreference(DownloadTaskSortColumn.Episode, false);
        await store.SaveSortAsync(episodeAsc);
        Assert.Equal(episodeAsc, await store.GetSortAsync());
    }

    [Theory]
    [InlineData("不是 JSON")]
    [InlineData("null")]
    [InlineData("{\"Column\":\"RemovedColumn\",\"Descending\":true}")]
    [InlineData("{\"Column\":999,\"Descending\":true}")]
    public async Task UnreadableStoredSort_FallsBackToDefault(string stored)
    {
        var settings = new MemoryApplicationSettingStore
        {
            Values =
            {
                [DownloadTaskFilterStore.SortKey] = (stored, false)
            }
        };

        var sort = await new DownloadTaskFilterStore(settings).GetSortAsync();

        Assert.Equal(DownloadTaskSortPreference.Default, sort);
    }
}
