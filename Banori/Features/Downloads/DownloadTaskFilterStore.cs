using Banori.Features.Settings;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Banori.Features.Downloads;

/// <summary>下载任务列表的持久化排序偏好：主排序列与升降序方向。</summary>
public sealed record DownloadTaskSortPreference(DownloadTaskSortColumn Column, bool Descending)
{
    public static DownloadTaskSortPreference Default { get; } = new(DownloadTaskSortColumn.AnimeName, false);
}

/// <summary>
///     下载任务列表状态筛选与排序偏好的持久化：刷新或重新进入页面后恢复用户的排除勾选与排序选择。
///     状态筛选以排除集合保存：未保存或空集合均表示全部状态默认勾选，新出现的状态天然默认显示；
///     旧版本保存的“已勾选状态集合”在尚未写入新键时自动折算为排除集合以平滑过渡。
/// </summary>
public sealed class DownloadTaskFilterStore(IApplicationSettingStore settingStore)
{
    public const string ExcludedStatusGroupsKey = "Downloads.ExcludedStatusFilter";
    public const string StatusGroupsKey         = "Downloads.StatusFilter";
    public const string SortKey                 = "Downloads.Sort";

    private static readonly JsonSerializerOptions SerializerOptions =
        new() { Converters = { new JsonStringEnumConverter() } };

    /// <summary>读取已保存的排除状态分组；未保存或内容无法解析（含已移除的枚举名）时回退为空集合（全部勾选）。</summary>
    public async Task<IReadOnlySet<DownloadStatusFilterGroup>> GetExcludedStatusGroupsAsync(
        CancellationToken cancellationToken = default)
    {
        var excludedJson = await settingStore.GetAsync(ExcludedStatusGroupsKey, cancellationToken);
        if (!string.IsNullOrWhiteSpace(excludedJson))
            return ParseGroupSet(excludedJson) ?? new HashSet<DownloadStatusFilterGroup>();

        var legacyJson = await settingStore.GetAsync(StatusGroupsKey, cancellationToken);
        if (string.IsNullOrWhiteSpace(legacyJson)) return new HashSet<DownloadStatusFilterGroup>();

        var legacyIncluded = ParseGroupSet(legacyJson);
        if (legacyIncluded is null) return new HashSet<DownloadStatusFilterGroup>();

        var excluded = DownloadStatusFilter.CreateAllGroups();
        excluded.ExceptWith(legacyIncluded);
        return excluded;
    }

    /// <summary>保存当前排除的状态分组；空集合表示全部状态默认勾选。</summary>
    public Task SaveExcludedStatusGroupsAsync(
        IReadOnlySet<DownloadStatusFilterGroup> excludedGroups, CancellationToken cancellationToken = default) =>
        settingStore.SetAsync(ExcludedStatusGroupsKey,
                              JsonSerializer.Serialize(excludedGroups.ToArray(), SerializerOptions), cancellationToken);

    private static HashSet<DownloadStatusFilterGroup>? ParseGroupSet(string json)
    {
        try
        {
            var groups = JsonSerializer.Deserialize<DownloadStatusFilterGroup[]>(json, SerializerOptions);
            return groups is null ? null : new HashSet<DownloadStatusFilterGroup>(groups);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>读取已保存的排序偏好；未保存或内容无法解析（含无效或已移除的枚举值）时回退为默认排序。</summary>
    public async Task<DownloadTaskSortPreference> GetSortAsync(CancellationToken cancellationToken = default)
    {
        var json = await settingStore.GetAsync(SortKey, cancellationToken);
        if (string.IsNullOrWhiteSpace(json)) return DownloadTaskSortPreference.Default;
        try
        {
            var preference = JsonSerializer.Deserialize<DownloadTaskSortPreference>(json, SerializerOptions);
            return preference is not null && Enum.IsDefined(preference.Column)
                ? preference
                : DownloadTaskSortPreference.Default;
        }
        catch (JsonException)
        {
            return DownloadTaskSortPreference.Default;
        }
    }

    /// <summary>保存当前主排序列与方向。</summary>
    public Task SaveSortAsync(DownloadTaskSortPreference sort, CancellationToken cancellationToken = default) =>
        settingStore.SetAsync(SortKey, JsonSerializer.Serialize(sort, SerializerOptions), cancellationToken);
}
