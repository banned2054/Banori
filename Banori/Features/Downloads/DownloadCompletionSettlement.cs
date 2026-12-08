using Banned.AniParser;
using Banned.AniParser.Models.Enums;
using Banori.Core.Torrents;
using Banori.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Banori.Features.Downloads;

/// <summary>
///     完成归档后的逐集现任切换与旧任务冗余退役。
///     只在任务正式路径已落位（无 ArchiveReview 阻塞）后执行；归档受阻期间保持旧现任与待完成优胜登记，
///     待人工解除冲突并重新核对归档确认后再由此收敛。
/// </summary>
internal static class DownloadCompletionSettlement
{
    public static async Task<List<Guid>> SettleAsync(
        ApplicationDbContext db, DownloadTask task, AniParser aniParser, DownloadEpisodeResolver episodeResolver,
        TimeProvider timeProvider, ILogger? logger, CancellationToken cancellationToken)
    {
        var retired = new List<Guid>();

        // 登记期替换对象的兜底收敛（常规翻转见 ApplyWinningEpisodesAsync 与 TryRetireExhaustedOwnersAsync）：
        // 职责耗尽才翻转，不再按完成状态无条件顶替；远端清理由对账清理环统一保留内容移除，此处不直接删种。
        if (task.ReplacesTaskId is { } arbitrationTargetId)
            retired.AddRange(await TryRetireExhaustedOwnersAsync(db, [arbitrationTargetId], task.Id, aniParser,
                                                                 episodeResolver, logger, cancellationToken));

        // 逐集切换现任：本任务的选中正片按文件级集数独立登记为该集可播放版本，并清掉自己此前
        // 登记的待完成优胜。已完成旧任务不再整任务翻 Replaced——旧合集可能仍有其他现任集，
        // 任务级替换字段自此只保留登记期摘要，现任关系以每集登记表为准。
        retired.AddRange(await SwitchEpisodeIncumbentsAsync(db, task, aniParser, episodeResolver, timeProvider, logger,
                                                            cancellationToken));
        return retired.Distinct().ToList();
    }

    /// <summary>
    ///     冗余退出评估（设计第四阶段）：检查职责是否全部耗尽——登记表不再引用其文件、选中内容
    ///     均已被其他现任覆盖、无人工固定资源且无未清操作日志（见 HasResidualDuties）。耗尽的
    ///     旧任务翻转为 Replaced 墓碑，下载器种子由对账清理环统一保留内容移除（deleteFiles=false），
    ///     完成时间不再构成豁免；多任务分别承接时，最后一项职责退出后在此收敛。调用方负责保存。
    /// </summary>
    public static async Task<List<Guid>> TryRetireExhaustedOwnersAsync(
        ApplicationDbContext db, IEnumerable<Guid> ownerTaskIds, Guid triggerTaskId, AniParser aniParser,
        DownloadEpisodeResolver episodeResolver, ILogger? logger, CancellationToken ct)
    {
        var retired = new List<Guid>();
        foreach (var ownerId in ownerTaskIds.Where(id => id != triggerTaskId).Distinct())
        {
            var owner = await db.DownloadTasks.Include(task => task.Files)
                                .SingleOrDefaultAsync(task => task.Id == ownerId, ct);
            if (owner is null || owner.ReplacedByTaskId is not null ||
                owner.Status is not (DownloadTaskStatus.Completed or DownloadTaskStatus.Downloading
                                                                  or DownloadTaskStatus.Paused))
                continue;
            if (owner.SubjectId is not { } subjectId) continue;

            var sourceScope = SourceScopes.FromSiteSource(owner.SiteSource);
            var dbRows      = await db.EpisodeVersions.Where(row => row.SubjectId == subjectId).ToListAsync(ct);
            var rows = dbRows.Concat(db.EpisodeVersions.Local.Where(row => row.SubjectId == subjectId &&
                                                                           db.Entry(row).State == EntityState.Added))
                             .ToList();
            if (DownloadTaskLookups.HasResidualDuties(aniParser, owner, owner.Files.ToList(), rows,
                                                      episodeResolver.EpisodeOf, sourceScope))
                continue;

            owner.Status           = DownloadTaskStatus.Replaced;
            owner.ReplacedByTaskId = triggerTaskId;
            owner.FailedStep       = null;
            owner.Error            = null;
            var trigger = await db.DownloadTasks.SingleOrDefaultAsync(task => task.Id == triggerTaskId, ct);
            trigger?.ReplacesTaskId ??= owner.Id;
            retired.Add(owner.Id);
            logger?.LogInformation("任务 {TaskId} 的全部职责已被承接（触发方 {TriggerTaskId}），翻转为被替换，等待冗余清理移除种子。",
                                   owner.Id, triggerTaskId);
        }

        return retired;
    }

    /// <summary>
    ///     完成收尾的逐集现任切换：选中正片按文件级集数（人工覆盖 &gt; 修正解析；唯一正片解析不出
    ///     集数时回退任务级集数）逐集登记为可播放版本，原先指向旧文件的关系保留为承接来源，
    ///     供删除回退；本任务此前登记的待完成优胜一并清空。
    /// </summary>
    private static async Task<List<Guid>> SwitchEpisodeIncumbentsAsync(
        ApplicationDbContext db, DownloadTask task, AniParser aniParser, DownloadEpisodeResolver episodeResolver,
        TimeProvider timeProvider, ILogger? logger, CancellationToken cancellationToken)
    {
        if (task.SubjectId is not { } subjectId) return [];
        var sourceScope = SourceScopes.FromSiteSource(task.SiteSource);
        var taskFiles = await db.DownloadTaskFiles.AsNoTracking()
                                .Where(file => file.DownloadTaskId == task.Id)
                                .ToListAsync(cancellationToken);
        var videos = taskFiles.Where(file => file is { Kind: DownloadFileKind.Anime, IsSelectedForDownload: true })
                              .ToList();
        if (videos.Count == 0 && task.Episode is not null)
        {
            // 文件全部不可解析（无内容分类）的单文件任务：任务级集数身份承载唯一文件。
            var selected = taskFiles.Where(file => file.IsSelectedForDownload).ToList();
            if (selected.Count == 1 &&
                DownloadTaskLookups.CanUseTaskEpisodeFallback(aniParser, selected[0])) videos = selected;
        }

        if (videos.Count == 0) return [];

        var byEpisode = new Dictionary<decimal, DownloadTaskFile>();
        foreach (var video in videos)
        {
            var episode = episodeResolver.EpisodeOf(task, video) ??
                          (task.Episode is { } taskEpisode &&
                           DownloadTaskLookups.IsSingleEpisodeCarrier(aniParser, task, video, taskEpisode, taskFiles)
                              ? taskEpisode
                              : null);
            if (episode is { } key) byEpisode.TryAdd(key, video);
        }

        if (byEpisode.Count == 0) return [];

        var fileIds = videos.Select(file => file.Id).ToHashSet();
        var rows = await db.EpisodeVersions
                           .Where(row => row.SubjectId == subjectId)
                           .ToListAsync(cancellationToken);
        var incumbentFileIds = rows.Where(row => row.IncumbentVideoFileId is not null)
                                   .Select(row => row.IncumbentVideoFileId!.Value)
                                   .ToList();
        var incumbentOwners = incumbentFileIds.Count == 0
            ? []
            : await db.DownloadTasks.Include(owner => owner.Files)
                      .Where(owner => owner.Files.Any(file => incumbentFileIds.Contains(file.Id)))
                      .ToListAsync(cancellationToken);
        var incumbentGuards =
            new Dictionary<Guid, (int Version, DownloadTaskStatus Status, Guid? ReplacedByTaskId,
                string? Group, EnumLanguage? Language)>();
        foreach (var row in rows.Where(row => row.SourceScope          == sourceScope &&
                                              row.IncumbentVideoFileId is not null))
        {
            var fileId = row.IncumbentVideoFileId!.Value;
            var owner  = incumbentOwners.FirstOrDefault(candidate => candidate.Files.Any(file => file.Id == fileId));
            var file   = owner?.Files.FirstOrDefault(candidate => candidate.Id == fileId);
            if (owner is null || file is null) continue;
            var (group, language) = ParseGroupAndLanguage(aniParser, file.OriginalRelativePath,
                                                          owner.NamingSnapshot);
            incumbentGuards[fileId] = (DownloadTaskLookups.EpisodeFileVersion(aniParser, owner, file, row.Episode),
                                       owner.Status, owner.ReplacedByTaskId, group, language);
        }

        var retiredOwnerIds = new List<Guid>();
        foreach (var (episode, video) in byEpisode)
        {
            // 重核归档二次结算时，若本集文件已在其他来源行登记为现任，沿用该行而不重复新建本源行。
            var row = rows.FirstOrDefault(item => item.Episode == episode && item.SourceScope == sourceScope) ??
                      rows.FirstOrDefault(item => item.Episode == episode && item.IncumbentVideoFileId == video.Id);
            var switchOwnRow = true;
            if (row is null)
            {
                row = new EpisodeVersion { SubjectId = subjectId, Episode = episode, SourceScope = sourceScope };
                db.EpisodeVersions.Add(row);
                rows.Add(row);
            }
            else if (row.IncumbentVideoFileId is { } incumbent &&
                     (row.PendingVideoFileId is not { } pending || !fileIds.Contains(pending)))
            {
                // 本任务不是登记在案的待完成优胜（未在对决中胜出，或属于不互相竞争的来源）。
                // 例外沿用条目链完成期替换的版本守卫（判定集中在 DownloadTaskLookups，与登记期
                // 同一实现）：现任所属任务已完成且版本不高于本集正片文件时仍允许切换——覆盖两个订阅
                // 条目任务先后完成、登记时互相豁免的场景。字幕组与语言都可比时只在同分区内切换。
                var (group, language) = ParseGroupAndLanguage(aniParser, video.OriginalRelativePath,
                                                              task.NamingSnapshot);
                if (!incumbentGuards.TryGetValue(incumbent, out var guard) ||
                    !DownloadTaskLookups.IsTakeoverEligibleIncumbent(guard.Status, guard.ReplacedByTaskId,
                                                                     guard.Version,
                                                                     DownloadTaskLookups.EpisodeFileVersion(aniParser,
                                                                         task, video, episode, taskFiles),
                                                                     guard.Group, guard.Language,
                                                                     group, language))
                    switchOwnRow = false;
            }

            if (switchOwnRow)
            {
                if (row.IncumbentVideoFileId is { } previousIncumbent && previousIncumbent != video.Id)
                {
                    row.SupersededVideoFileId = previousIncumbent;
                    var previousOwner = incumbentOwners.FirstOrDefault(owner =>
                                                                           owner.Files.Any(file => file.Id ==
                                                                               previousIncumbent));
                    if (previousOwner is not null) retiredOwnerIds.Add(previousOwner.Id);
                }

                row.IncumbentVideoFileId = video.Id;
                if (row.PendingVideoFileId is { } ownPending && fileIds.Contains(ownPending))
                    row.PendingVideoFileId = null;
                row.UpdatedAtUtc = timeProvider.GetUtcNow();
            }

            // 跨来源顶替切换：只切换登记期明确挂了本任务 PendingVideoFileId 的异源旧版行，
            // 未挂 Pending 的同组同语言同版本跨源共存行保持不动。
            foreach (var crossRow in rows.Where(item => item.Episode            == episode    &&
                                                        item.SourceScope        != sourceScope &&
                                                        item.PendingVideoFileId is { } pendingId &&
                                                        fileIds.Contains(pendingId)))
            {
                if (crossRow.IncumbentVideoFileId is { } previousCross && previousCross != video.Id)
                {
                    crossRow.SupersededVideoFileId = previousCross;
                    var previousOwner = incumbentOwners.FirstOrDefault(owner =>
                                                                           owner.Files.Any(file => file.Id ==
                                                                               previousCross));
                    if (previousOwner is not null) retiredOwnerIds.Add(previousOwner.Id);
                }

                crossRow.IncumbentVideoFileId = video.Id;
                crossRow.PendingVideoFileId   = null;
                crossRow.UpdatedAtUtc         = timeProvider.GetUtcNow();
            }
        }

        // 冗余退出评估：被顶替的旧现任职责可能就此全部耗尽——已完成旧任务不再豁免（设计
        // 第四阶段），最后一项职责退出后即翻转为被替换，由对账清理环统一保留内容移除。
        return await TryRetireExhaustedOwnersAsync(db, retiredOwnerIds, task.Id, aniParser, episodeResolver, logger,
                                                   cancellationToken);
    }

    /// <summary>
    ///     完成期版本守卫的字幕组与语言：文件名可解析时取解析结果，解析失败才回退命名要素快照；
    ///     任一值缺失时由守卫本身按历史版本规则处理，不在此猜测。
    /// </summary>
    internal static (string? Group, EnumLanguage? Language) ParseGroupAndLanguage(
        AniParser parser, string path, string? namingIngredients)
    {
        var parsed = parser.Parse(DownloadEpisodeResolver.FileName(path));
        if (parsed is not null) return (parsed.Group, parsed.Language);

        var ingredients = TorrentNamingIngredients.FromJson(namingIngredients);
        var language = Enum.TryParse(ingredients?.Language, true, out EnumLanguage parsedLanguage)
            ? parsedLanguage
            : (EnumLanguage?)null;
        return (ingredients?.Group, language);
    }
}
