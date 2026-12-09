using Banned.AniParser;
using Banori.Core.Subjects;
using Banori.Core.Torrents;
using Banori.Data;
using Banori.Features.Downloads;
using Microsoft.EntityFrameworkCore;

namespace Banori.Features.Anime;

/// <summary>动画总览页的一张卡片：Subject 的展示名、封面与其下全部单集现任任务。</summary>
public sealed record AnimeCard(
    int                         SubjectId,
    string                      DisplayName,
    string?                     ImageUrl,
    IReadOnlyList<AnimeEpisode> Episodes,
    string?                     AirDate,
    DateTimeOffset?             FirstTorrentAtUtc,
    DateTimeOffset?             LastTorrentAtUtc);

/// <summary>一个同集（按任务级或合集文件解析的集数分组）及其现任任务；被替换的旧版本不参与聚合。</summary>
public sealed record AnimeEpisode(decimal Episode, AnimeEpisodeLine Final);

/// <summary>单集的现任下载任务：字幕组、语言、版本与登记时间取自任务快照，状态取自执行链。</summary>
public sealed record AnimeEpisodeLine(
    Guid               TaskId,
    string             Group,
    string?            Language,
    int                Version,
    DateTimeOffset     CreatedAtUtc,
    DownloadTaskStatus Status);

/// <summary>
///     动画总览查询：把下载任务按 Subject 与集数聚合为封面墙数据。
///     只要有任务才出现：未产生下载的 RSS 条目不显示；被替换的旧版本任务也不显示，每集只剩现任。
///     单集任务取任务级集数，合集任务从选中的内容文件解析各集集数并展开。
/// </summary>
public sealed class AnimeQueries(
    IDbContextFactory<ApplicationDbContext> dbContextFactory,
    DownloadEpisodeResolver?                episodeResolver = null)
{
    private readonly DownloadEpisodeResolver _episodeResolver =
        episodeResolver ?? new DownloadEpisodeResolver(new AniParser(), new SubjectEpisodeCorrectionPolicy());

    public async Task<IReadOnlyList<AnimeCard>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var tasks = await db.DownloadTasks.AsNoTracking()
                            .Where(task => task.SubjectId != null &&
                                           task.Status    != DownloadTaskStatus.Replaced)
                            .Select(task => new TaskRow(
                                        task.Id,
                                        task.SubjectId!.Value,
                                        task.Episode,
                                        task.NamingIngredients,
                                        task.Version,
                                        task.Status,
                                        task.CreatedAtUtc))
                            .ToListAsync(cancellationToken);
        if (tasks.Count == 0) return [];

        var filesByTaskId = await LoadCollectionFilesAsync(db, tasks, cancellationToken);
        var rows          = ExpandEpisodeRows(tasks, filesByTaskId);
        if (rows.Count == 0) return [];

        var subjectIds = rows.Select(row => row.SubjectId).Distinct().ToList();
        var subjects = await db.MediaSubjects.AsNoTracking()
                               .Where(subject => subjectIds.Contains(subject.Id))
                               .Select(subject => new
                                {
                                    subject.Id,
                                    subject.Name,
                                    subject.NameCn,
                                    subject.ImageUrl,
                                    subject.AirDate
                                })
                               .ToDictionaryAsync(subject => subject.Id, cancellationToken);

        // 登记历史取该 Subject 下仍保留的全部任务：不过滤状态与集数，落选与旧版本也计入。
        // 只投影两列并在内存里取极值，避开 EF Core 对 DateTimeOffset 的 Min/Max 翻译差异。
        var registrations = await db.DownloadTasks.AsNoTracking()
                                     .Where(task => task.SubjectId != null &&
                                                    subjectIds.Contains(task.SubjectId!.Value))
                                     .Select(task => new
                                      {
                                          SubjectId = task.SubjectId!.Value,
                                          task.CreatedAtUtc
                                      })
                                     .ToListAsync(cancellationToken);
        var ranges = registrations.GroupBy(row => row.SubjectId)
                                  .ToDictionary(group => group.Key,
                                                group => (First: (DateTimeOffset?)group.Min(row => row.CreatedAtUtc),
                                                          Last:  (DateTimeOffset?)group.Max(row => row.CreatedAtUtc)));

        return rows.GroupBy(row => row.SubjectId)
                   .Select(group =>
                    {
                        subjects.TryGetValue(group.Key, out var subject);
                        ranges.TryGetValue(group.Key, out var range);
                        var displayName = subject is null             ? $"#{group.Key}" :
                            string.IsNullOrWhiteSpace(subject.NameCn) ? subject.Name : subject.NameCn;
                        return new AnimeCard(group.Key, displayName, subject?.ImageUrl,
                                             group.GroupBy(row => row.Episode)
                                                  .OrderBy(episode => episode.Key)
                                                  .Select(episode => new AnimeEpisode(
                                                           episode.Key,
                                                           episode.Select(row =>
                                                                   {
                                                                       // 字幕组与语言取任务自带的命名要素快照；旧行没有合法 JSON 时回退占位字幕组。
                                                                       var ingredients =
                                                                           TorrentNamingIngredients
                                                                              .FromJson(row.NamingIngredients);
                                                                       var group = ingredients?.Group;
                                                                       return new AnimeEpisodeLine(
                                                                        row.Id,
                                                                        string.IsNullOrWhiteSpace(group)
                                                                            ? "未知字幕组"
                                                                            : group,
                                                                        ingredients?.Language, row.Version,
                                                                        row.CreatedAtUtc, row.Status);
                                                                   })
                                                                  .OrderByDescending(line => line.Version)
                                                                  .ThenByDescending(line => line.CreatedAtUtc)
                                                                  .First()))
                                                  .ToList(),
                                             subject?.AirDate,
                                             range.First,
                                             range.Last);
                    })
                   .OrderBy(card => card.DisplayName, StringComparer.CurrentCulture)
                   .ToList();
    }

    private static async Task<Dictionary<Guid, List<CollectionFileRow>>> LoadCollectionFilesAsync(
        ApplicationDbContext db, IReadOnlyList<TaskRow> tasks, CancellationToken cancellationToken)
    {
        var collectionTaskIds = tasks.Where(task => task.Episode is null).Select(task => task.Id).ToList();
        if (collectionTaskIds.Count == 0) return [];

        var files = await db.DownloadTaskFiles.AsNoTracking()
                            .Where(file => collectionTaskIds.Contains(file.DownloadTaskId) &&
                                           file.IsSelectedForDownload &&
                                           file.Kind != DownloadFileKind.Seed)
                            .Select(file => new CollectionFileRow(
                                        file.DownloadTaskId,
                                        file.Kind,
                                        file.EpisodeNumberOverride,
                                        file.EpisodeEndOverride,
                                        file.OriginalRelativePath))
                            .ToListAsync(cancellationToken);

        return files.GroupBy(file => file.DownloadTaskId)
                    .ToDictionary(group => group.Key, group => group.ToList());
    }

    private List<TaskEpisodeRow> ExpandEpisodeRows(
        IReadOnlyList<TaskRow> tasks, IReadOnlyDictionary<Guid, List<CollectionFileRow>> filesByTaskId)
    {
        var rows = new List<TaskEpisodeRow>(tasks.Count);
        foreach (var task in tasks)
        {
            if (task.Episode is { } singleEpisode)
            {
                rows.Add(new TaskEpisodeRow(task.SubjectId, singleEpisode, task.Id, task.NamingIngredients,
                                            task.Version, task.Status, task.CreatedAtUtc));
                continue;
            }

            if (!filesByTaskId.TryGetValue(task.Id, out var files)) continue;

            var seenEpisodes = new HashSet<decimal>();
            foreach (var file in files)
            {
                var episode = _episodeResolver.EpisodeOf(task.SubjectId, file.Kind, file.EpisodeNumberOverride,
                                                         file.EpisodeEndOverride, file.OriginalRelativePath);
                if (episode is not { } resolved || !seenEpisodes.Add(resolved)) continue;

                rows.Add(new TaskEpisodeRow(task.SubjectId, resolved, task.Id, task.NamingIngredients,
                                            task.Version, task.Status, task.CreatedAtUtc));
            }
        }

        return rows;
    }

    private sealed record TaskRow(
        Guid               Id,
        int                SubjectId,
        decimal?           Episode,
        string?            NamingIngredients,
        int                Version,
        DownloadTaskStatus Status,
        DateTimeOffset     CreatedAtUtc);

    private sealed record CollectionFileRow(
        Guid             DownloadTaskId,
        DownloadFileKind Kind,
        decimal?         EpisodeNumberOverride,
        decimal?         EpisodeEndOverride,
        string           OriginalRelativePath);

    private sealed record TaskEpisodeRow(
        int                SubjectId,
        decimal            Episode,
        Guid               Id,
        string?            NamingIngredients,
        int                Version,
        DownloadTaskStatus Status,
        DateTimeOffset     CreatedAtUtc);
}
