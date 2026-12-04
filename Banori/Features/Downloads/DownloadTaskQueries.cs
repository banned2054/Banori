using Banned.AniParser.Models.Enums;
using Banori.Core.Rules.Selection;
using Banori.Core.Torrents;
using Banori.Data;
using Banori.Features.Settings;
using Banori.Integrations.Qbittorrent;
using Microsoft.EntityFrameworkCore;
using System.Text;

namespace Banori.Features.Downloads;

/// <summary>下载任务列表的只读投影查询：搜索在 SQL 端完成后单趟计算四维联动候选项与有序 ID，展示不依赖登记编排与下载执行的客户端。</summary>
public sealed class DownloadTaskQueries(
    IDbContextFactory<ApplicationDbContext> dbContextFactory,
    ManageQbittorrentSettings?              qbittorrentSettings   = null,
    ManageSelectionRuleSettings?            selectionRuleSettings = null)
{
    /// <summary>LIKE 转义符：用户输入中的 %、_ 与反斜杠按字面匹配，不当作通配符。</summary>
    private const string LikeEscape = "\\";

    public async Task<DownloadTaskListPage> ListAsync(
        DownloadTaskListFilter filter, CancellationToken cancellationToken = default)
    {
        await using var db         = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var             pageSize   = Math.Clamp(filter.PageSize, 1, 200);
        var             snapshot   = await QuerySnapshotAsync(db, filter, cancellationToken);
        var             totalCount = snapshot.TaskIds.Count;
        var             pageCount  = Math.Max(1, (int)Math.Ceiling(totalCount / (double)pageSize));
        var             page       = Math.Clamp(filter.Page, 1, pageCount);
        if (totalCount == 0) return new DownloadTaskListPage([], page, pageSize, 0, snapshot.Facets);

        var pageIds = snapshot.TaskIds.Skip((page - 1) * pageSize).Take(pageSize).ToArray();
        var items   = await LoadSummariesByIdsAsync(db, pageIds, cancellationToken);
        return new DownloadTaskListPage(items, page, pageSize, totalCount, snapshot.Facets);
    }

    public async Task<DownloadTaskIndexSnapshot> ListIdsAsync(
        DownloadTaskListFilter filter, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await QuerySnapshotAsync(db, filter, cancellationToken);
    }

    public async Task<IReadOnlyList<DownloadTaskView>> GetSummariesByIdsAsync(
        IReadOnlyList<Guid> ids, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0) return [];

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await LoadSummariesByIdsAsync(db, ids, cancellationToken);
    }

    public async Task<DownloadTaskView?> GetDetailAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return (await LoadSummariesByIdsAsync(db, [taskId], cancellationToken)).SingleOrDefault();
    }

    /// <summary>按任务 ID 读取已持久化的原始 .torrent 字节与安全文件名；任务不存在或字节为空时返回 null。</summary>
    public async Task<DownloadTaskTorrentPayload?> GetTorrentFileAsync(
        Guid taskId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.DownloadTasks.AsNoTracking()
                          .Where(task => task.Id == taskId)
                          .Select(task => new { task.TorrentFile, task.NamingSnapshot, task.InfoHash })
                          .SingleOrDefaultAsync(cancellationToken);
        if (row is null || row.TorrentFile.Length == 0) return null;

        var baseName = !string.IsNullOrWhiteSpace(row.NamingSnapshot) ? row.NamingSnapshot :
                       !string.IsNullOrWhiteSpace(row.InfoHash)       ? row.InfoHash : taskId.ToString("N");
        return new DownloadTaskTorrentPayload(row.TorrentFile, BuildTorrentFileName(baseName, taskId));
    }

    private static string BuildTorrentFileName(string rawName, Guid taskId)
    {
        var cleaned = new StringBuilder(rawName.Length + 8);
        foreach (var ch in rawName.Trim())
        {
            if (char.IsControl(ch) || ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*')
                cleaned.Append('_');
            else
                cleaned.Append(ch);
        }

        var name = cleaned.ToString().Trim().TrimEnd('.');
        if (name.Length == 0) name = taskId.ToString("N");
        return name.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) ? name : $"{name}.torrent";
    }

    private async Task<DownloadTaskIndexSnapshot> QuerySnapshotAsync(
        ApplicationDbContext db, DownloadTaskListFilter filter, CancellationToken cancellationToken)
    {
        var hasSearch = filter.SearchText.Trim().Length > 0;
        var query     = ApplySearch(db.DownloadTasks.AsNoTracking(), filter.SearchText);

        // SQLite 不支持 DateTimeOffset 的 ORDER BY 与比较，且排序与四维交叉联动计数都需读取
        // 轻量字段与命名要素：搜索在 SQL 端完成后单趟投影，一次解析要素 JSON 同时产出有序 ID 与候选项。
        var selectionRules = selectionRuleSettings is null
            ? null
            : await selectionRuleSettings.GetAsync(cancellationToken);
        var rawRows = await query.Select(task => new
                                  {
                                      task.Id,
                                      SubjectName = task.Subject == null
                                          ? null
                                          : string.IsNullOrWhiteSpace(task.Subject.NameCn)
                                              ? task.Subject.Name
                                              : task.Subject.NameCn,
                                      task.NamingSnapshot,
                                      FeedTitle = task.FeedItem == null ? null : task.FeedItem.Title,
                                      task.Episode,
                                      task.NamingIngredients,
                                      task.Version,
                                      task.CreatedAtUtc,
                                      task.SiteSource,
                                      task.Status,
                                      task.IsUserPaused,
                                      task.IsSystemPaused,
                                      task.LastObservedCategory,
                                      task.VerificationIntent,
                                      task.TorrentMissingAtUtc
                                  })
                                  .ToListAsync(cancellationToken);
        var unfilteredTotalCount = hasSearch
            ? await db.DownloadTasks.AsNoTracking().CountAsync(cancellationToken)
            : rawRows.Count;
        if (rawRows.Count == 0)
            return new DownloadTaskIndexSnapshot([], new DownloadTaskFilterFacets([], [], [], [], unfilteredTotalCount));

        var excludedStatuses = filter.ExcludedStatusGroups;
        var excludedSources = filter.ExcludedSiteSources.Count == 0
            ? null
            : new HashSet<string>(filter.ExcludedSiteSources, StringComparer.OrdinalIgnoreCase);
        var excludedLanguages = filter.ExcludedLanguages.Count == 0
            ? null
            : new HashSet<string>(filter.ExcludedLanguages, StringComparer.Ordinal);
        var excludedGroups = filter.ExcludedSubtitleGroups.Count == 0
            ? null
            : new HashSet<string>(filter.ExcludedSubtitleGroups, StringComparer.OrdinalIgnoreCase);

        var statusCounts    = new Dictionary<DownloadStatusFilterGroup, int>();
        var sourceCounts    = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var sourceDisplay   = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var languageCounts  = new Dictionary<string, int>(StringComparer.Ordinal);
        var groupCounts     = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var groupDisplay    = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var keys            = new List<SortKey>(rawRows.Count);

        foreach (var row in rawRows)
        {
            var ingredients = TorrentNamingIngredients.FromJson(row.NamingIngredients);
            var rawLanguage = ingredients?.Language;
            var language    = string.IsNullOrWhiteSpace(rawLanguage) ? null : rawLanguage;
            var rawGroup    = ingredients?.Group;
            var group = string.IsNullOrWhiteSpace(rawGroup) ||
                        string.Equals(rawGroup, rawLanguage, StringComparison.OrdinalIgnoreCase)
                ? null
                : rawGroup;

            var sourceKey   = string.IsNullOrWhiteSpace(row.SiteSource) ? string.Empty : row.SiteSource.Trim();
            var languageKey = language ?? string.Empty;
            var groupKey    = group    ?? string.Empty;

            var primaryStatus = StatusGroupOf(row.Status, row.IsUserPaused, row.IsSystemPaused,
                                              row.LastObservedCategory, row.VerificationIntent);
            var isMissingCompleted = row.Status == DownloadTaskStatus.Completed && row.TorrentMissingAtUtc != null;
            var statusMatch = excludedStatuses.Count == 0 ||
                              (isMissingCompleted
                                  ? !excludedStatuses.Contains(DownloadStatusFilterGroup.Completed) ||
                                    !excludedStatuses.Contains(DownloadStatusFilterGroup.Lost)
                                  : !excludedStatuses.Contains(primaryStatus));
            var sourceMatch   = excludedSources   is null || !excludedSources.Contains(sourceKey);
            var languageMatch = excludedLanguages is null || !excludedLanguages.Contains(languageKey);
            var groupMatch    = excludedGroups    is null || !excludedGroups.Contains(groupKey);

            // 各维度候选项按“排除自身筛选、套用其余筛选与搜索词”交叉联动统计。
            if (sourceMatch && languageMatch && groupMatch)
            {
                Increment(statusCounts, primaryStatus);
                if (isMissingCompleted) Increment(statusCounts, DownloadStatusFilterGroup.Lost);
            }

            if (statusMatch && languageMatch && groupMatch)
            {
                Increment(sourceCounts, sourceKey);
                sourceDisplay.TryAdd(sourceKey, sourceKey);
            }

            if (statusMatch && sourceMatch && groupMatch)
                Increment(languageCounts, languageKey);

            if (statusMatch && sourceMatch && languageMatch)
            {
                Increment(groupCounts, groupKey);
                groupDisplay.TryAdd(groupKey, groupKey);
            }

            if (statusMatch && sourceMatch && languageMatch && groupMatch)
                keys.Add(BuildSortKey(row.Id,
                                      row.SubjectName,
                                      row.NamingSnapshot,
                                      row.FeedTitle,
                                      row.Episode,
                                      group,
                                      language,
                                      row.Version,
                                      row.CreatedAtUtc,
                                      selectionRules));
        }

        keys.Sort(new SortKeyComparer(filter.SortColumn, filter.SortDescending, selectionRules));
        var orderedIds = keys.Select(key => key.Id).ToList();
        var facets = BuildFacets(statusCounts, sourceCounts, sourceDisplay, languageCounts,
                                 groupCounts, groupDisplay, selectionRules, unfilteredTotalCount);
        return new DownloadTaskIndexSnapshot(orderedIds, facets);
    }

    private static void Increment<TKey>(Dictionary<TKey, int> counts, TKey key) where TKey : notnull =>
        counts[key] = counts.GetValueOrDefault(key) + 1;

    /// <summary>
    ///     与 DownloadStatusFilter.GroupOf(view.Phase) 保持同一归组口径（由等价性测试锁定一致）：
    ///     准备暂停、隔离与未确认校验归「准备与校验中」，人工暂停优先归「已暂停」，
    ///     确认缺种的已完成任务在调用侧额外计入「丢失」。
    /// </summary>
    private static DownloadStatusFilterGroup StatusGroupOf(
        DownloadTaskStatus          status,
        bool                        isUserPaused,
        bool                        isSystemPaused,
        QbittorrentTorrentCategory? lastObservedCategory,
        string?                     verificationIntent)
    {
        switch (status)
        {
            case DownloadTaskStatus.PendingSubmit : return DownloadStatusFilterGroup.WaitingSubmit;
            case DownloadTaskStatus.Submitting    : return DownloadStatusFilterGroup.WaitingAddConfirm;
            case DownloadTaskStatus.Completed     : return DownloadStatusFilterGroup.Completed;
            case DownloadTaskStatus.Failed        : return DownloadStatusFilterGroup.Failed;
            case DownloadTaskStatus.Lost          : return DownloadStatusFilterGroup.Lost;
            case DownloadTaskStatus.Replaced      : return DownloadStatusFilterGroup.Replaced;
            case DownloadTaskStatus.Downloading :
                return isSystemPaused || lastObservedCategory == QbittorrentTorrentCategory.Checking
                    ? DownloadStatusFilterGroup.PreparingChecking
                    : DownloadStatusFilterGroup.Downloading;
            case DownloadTaskStatus.Paused :
            {
                var step = string.IsNullOrWhiteSpace(verificationIntent)
                    ? null
                    : DownloadVerificationIntent.FromJson(verificationIntent)?.Step;
                if (step == DownloadVerificationStep.Unconfirmed)
                    return isUserPaused
                        ? DownloadStatusFilterGroup.Paused
                        : DownloadStatusFilterGroup.PreparingChecking;
                if (step is null && lastObservedCategory == QbittorrentTorrentCategory.Checking)
                    return DownloadStatusFilterGroup.PreparingChecking;
                return DownloadStatusFilterGroup.Paused;
            }
            default : return DownloadStatusFilterGroup.Replaced;
        }
    }

    private static DownloadTaskFilterFacets BuildFacets(
        Dictionary<DownloadStatusFilterGroup, int> statusCounts,
        Dictionary<string, int>                    sourceCounts,
        Dictionary<string, string>                 sourceDisplay,
        Dictionary<string, int>                    languageCounts,
        Dictionary<string, int>                    groupCounts,
        Dictionary<string, string>                 groupDisplay,
        SelectionRuleConfig?                       selectionRules,
        int                                        unfilteredTotalCount)
    {
        var statusOptions = new List<DownloadFilterOption<DownloadStatusFilterGroup>>(statusCounts.Count);
        foreach (var group in DownloadStatusFilter.Choices)
            if (statusCounts.TryGetValue(group, out var count) && count > 0)
                statusOptions.Add(new DownloadFilterOption<DownloadStatusFilterGroup>(group, count));

        var knownLabels   = new HashSet<string>(TorrentSiteSource.AllLabels, StringComparer.OrdinalIgnoreCase);
        var sourceOptions = new List<DownloadFilterOption<string>>(sourceCounts.Count);
        foreach (var label in TorrentSiteSource.AllLabels)
            if (sourceCounts.TryGetValue(label, out var count) && count > 0)
                sourceOptions.Add(new DownloadFilterOption<string>(label, count));
        foreach (var pair in sourceCounts
                            .Where(pair => pair.Key.Length > 0 && pair.Value > 0 && !knownLabels.Contains(pair.Key))
                            .OrderBy(pair => sourceDisplay[pair.Key], StringComparer.OrdinalIgnoreCase))
            sourceOptions.Add(new DownloadFilterOption<string>(sourceDisplay[pair.Key], pair.Value));
        if (sourceCounts.TryGetValue(string.Empty, out var emptySourceCount) && emptySourceCount > 0)
            sourceOptions.Add(new DownloadFilterOption<string>(string.Empty, emptySourceCount));

        var languageOptions = languageCounts
                             .Where(pair => pair.Key.Length > 0 && pair.Value > 0)
                             .OrderByDescending(pair => pair.Value)
                             .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                             .Select(pair => new DownloadFilterOption<string>(pair.Key, pair.Value))
                             .ToList();
        if (languageCounts.TryGetValue(string.Empty, out var emptyLanguageCount) && emptyLanguageCount > 0)
            languageOptions.Add(new DownloadFilterOption<string>(string.Empty, emptyLanguageCount));

        // 字幕组沿用择优规则优先级 + 组名排序，无字幕组哨兵始终排在末尾。
        var groupOptions = groupCounts
                          .Where(pair => pair.Key.Length > 0 && pair.Value > 0)
                          .Select(pair => new DownloadFilterOption<string>(groupDisplay[pair.Key], pair.Value))
                          .OrderBy(option => FindGroupRank(option.Value, selectionRules))
                          .ThenBy(option => option.Value, StringComparer.OrdinalIgnoreCase)
                          .ToList();
        if (groupCounts.TryGetValue(string.Empty, out var emptyGroupCount) && emptyGroupCount > 0)
            groupOptions.Add(new DownloadFilterOption<string>(string.Empty, emptyGroupCount));

        return new DownloadTaskFilterFacets(statusOptions, sourceOptions, languageOptions,
                                            groupOptions, unfilteredTotalCount);
    }

    private async Task<IReadOnlyList<DownloadTaskView>> LoadSummariesByIdsAsync(
        ApplicationDbContext db, IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0) return [];

        var distinctIds = ids.Distinct().ToArray();
        var rows = await db.DownloadTasks.AsNoTracking()
                           .Where(task => distinctIds.Contains(task.Id))
                           .Select(task => new TaskSummaryRow(task.Id,
                                                              task.FeedItemId,
                                                              task.InfoHash,
                                                              task.FeedItem == null ? null : task.FeedItem.Title,
                                                              task.SubjectId,
                                                              task.Subject == null
                                                                  ? null
                                                                  : string.IsNullOrWhiteSpace(task.Subject.NameCn)
                                                                      ? task.Subject.Name
                                                                      : task.Subject.NameCn,
                                                              task.Episode,
                                                              task.NamingIngredients,
                                                              task.Version,
                                                              task.Status,
                                                              task.IsUserPaused,
                                                              task.IsSystemPaused,
                                                              task.Progress,
                                                              task.TotalSize,
                                                              task.NamingSnapshot,
                                                              task.SiteSource,
                                                              task.FailedStep,
                                                              task.Error,
                                                              task.CreatedAtUtc,
                                                              task.SubmittedAtUtc,
                                                              task.CompletedAtUtc,
                                                              task.ReplacesTaskId,
                                                              task.ReplacedByTaskId,
                                                              task.PreparationStage,
                                                              task.ArchiveReview,
                                                              task.IsolationState,
                                                              task.VerificationIntent,
                                                              task.ExternalStopObservedAtUtc,
                                                              task.RunRecovery,
                                                              task.LastSyncedAtUtc,
                                                              task.LastObservedCategory,
                                                              task.NextObservationAtUtc,
                                                              task.TorrentMissingAtUtc,
                                                              task.AttemptCount,
                                                              task.PathDecision,
                                                              task.PendingSavePath != null ||
                                                              task.Files.Any(file => file.PendingRenameTo != null),
                                                              task.TorrentFile.Length > 0))
                           .ToListAsync(cancellationToken);
        if (rows.Count == 0) return [];

        // 下载器就绪只读取一次：等待提交的解释需要同一快照，不能每个任务重复读设置。
        var settings        = qbittorrentSettings is null ? null : await qbittorrentSettings.GetAsync(cancellationToken);
        var downloaderReady = settings is { Enabled: true, IsConfigured: true };
        var rowsById        = rows.ToDictionary(row => row.Id);
        var orderedRows     = ids.Where(rowsById.ContainsKey).Select(id => rowsById[id]).ToList();
        var relatedNames    = await RelatedNamesAsync(db, orderedRows, cancellationToken);
        return orderedRows.Select(row => ToView(row, relatedNames, downloaderReady)).ToList();
    }

    /// <summary>
    ///     搜索：条目名（中文名缺失或空白时回退原名，与列表显示标题同一口径）、种子原始名、命名快照
    ///     与字幕组（要素 JSON 的 "group" 值），四者 OR；LIKE 通配符已转义为字面匹配，
    ///     SQLite 对 ASCII 大小写不敏感，MySQL 取决于列排序规则。
    /// </summary>
    private static IQueryable<DownloadTask> ApplySearch(IQueryable<DownloadTask> query, string searchText)
    {
        var keyword = searchText.Trim();
        if (keyword.Length == 0) return query;

        var pattern      = ContainsPattern(keyword);
        var groupPattern = GroupContainsPattern(keyword);
        return query.Where(task =>
                               EF.Functions.Like(task.Subject == null
                                                     ? null
                                                     : string.IsNullOrWhiteSpace(task.Subject.NameCn)
                                                         ? task.Subject.Name
                                                         : task.Subject.NameCn,
                                                 pattern, LikeEscape) ||
                               EF.Functions.Like(task.FeedItem == null ? null : task.FeedItem.Title, pattern,
                                                 LikeEscape)                               ||
                               EF.Functions.Like(task.NamingSnapshot, pattern, LikeEscape) ||
                               EF.Functions.Like(task.NamingIngredients, groupPattern, LikeEscape));
    }

    /// <summary>包含匹配的 LIKE 模式：先转义用户输入，通配符按字面处理。</summary>
    private static string ContainsPattern(string keyword) =>
        $"%{EscapeLikePattern(keyword)}%";

    /// <summary>
    ///     字幕组包含匹配：要素 JSON 键序固定（group 紧跟 source），以「"group":" 开头、"，"source": 收尾」
    ///     圈定组名值，关键词必须落在该值内部——尾部只写引号会让通配符扫进后续字段（语言等）造成误命中。
    /// </summary>
    private static string GroupContainsPattern(string keyword) =>
        $"%\"group\":\"%{EscapeLikePattern(JsonStringLiteral(keyword))}%\",\"source\":%";

    private static string EscapeLikePattern(string value) =>
        value.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");

    /// <summary>
    ///     按 System.Text.Json 默认编码把值渲染成 JSON 字符串字面量内容：非 ASCII、控制字符与
    ///     HTML 敏感字符转义为 \uXXXX（UTF-16 代理项逐码元转义），与要素 JSON 的存储一致；
    ///     其余可打印 ASCII 保持原样。
    /// </summary>
    private static string JsonStringLiteral(string value)
    {
        var builder = new StringBuilder(value.Length + 8);
        foreach (var character in value)
            if (character < 0x20 || character > 0x7E ||
                character is '<' or '>' or '&' or '\'' or '+' or '"' or '\\')
                builder.Append("\\u").Append(((int)character).ToString("X4"));
            else
                builder.Append(character);

        return builder.ToString();
    }

    private static async Task<IReadOnlyDictionary<Guid, string>> RelatedNamesAsync(
        ApplicationDbContext db, IReadOnlyList<TaskSummaryRow> rows, CancellationToken cancellationToken)
    {
        var relatedIds = rows.SelectMany(row =>
                              {
                                  var decision = DownloadPathDecision.FromJson(row.PathDecision);
                                  return new[] { row.ReplacesTaskId, row.ReplacedByTaskId, decision?.RelatedTaskId };
                              })
                             .Where(value => value is not null)
                             .Select(value => value!.Value)
                             .Distinct()
                             .ToList();
        if (relatedIds.Count == 0) return new Dictionary<Guid, string>();
        return await db.DownloadTasks.AsNoTracking()
                       .Where(task => relatedIds.Contains(task.Id))
                       .ToDictionaryAsync(task => task.Id, task => task.NamingSnapshot, cancellationToken);
    }

    private static DownloadTaskView ToView(
        TaskSummaryRow row, IReadOnlyDictionary<Guid, string> relatedNames, bool downloaderReady)
    {
        var ingredients   = TorrentNamingIngredients.FromJson(row.NamingIngredients);
        var archiveReview = DownloadArchiveReview.FromJson(row.ArchiveReview);
        var intent        = DownloadVerificationIntent.FromJson(row.VerificationIntent);
        var decision      = DownloadPathDecision.FromJson(row.PathDecision);
        var runRecovery   = DownloadRunRecovery.FromJson(row.RunRecovery);
        return new DownloadTaskView
        {
            Id               = row.Id,
            FeedItemId       = row.FeedItemId,
            InfoHash         = row.InfoHash,
            TorrentName      = row.TorrentName,
            SubjectId        = row.SubjectId,
            SubjectName      = row.SubjectName,
            Episode          = row.Episode,
            EpisodeText      = ingredients?.EpisodeText,
            Version          = row.Version,
            SubtitleGroup    = ingredients?.Group,
            SubtitleLanguage = ingredients?.Language,
            Status           = row.Status,
            IsUserPaused     = row.IsUserPaused,
            IsSystemPaused   = row.IsSystemPaused,
            Progress         = row.Progress,
            TotalSize        = row.TotalSize,
            NamingSnapshot   = row.NamingSnapshot,
            SiteSource       = row.SiteSource,
            FailedStep       = row.FailedStep,
            Error            = row.Error,
            CreatedAtUtc     = row.CreatedAtUtc,
            SubmittedAtUtc   = row.SubmittedAtUtc,
            CompletedAtUtc   = row.CompletedAtUtc,
            ReplacesTaskId   = row.ReplacesTaskId,
            ReplacesNaming = row.ReplacesTaskId is { } replacedId
                ? relatedNames.GetValueOrDefault(replacedId)
                : null,
            ReplacedByTaskId = row.ReplacedByTaskId,
            ReplacedByNaming = row.ReplacedByTaskId is { } replacedById
                ? relatedNames.GetValueOrDefault(replacedById)
                : null,
            PreparationStage         = row.PreparationStage,
            ArchiveReviewReason      = archiveReview?.Reason,
            IsolationState           = row.IsolationState,
            VerificationStep         = intent?.Step,
            VerificationRequestState = intent?.RequestState,
            VerificationRound        = intent?.Round            ?? 0,
            ObservedChecking         = intent?.ObservedChecking ?? false,
            CompletionEvidence       = intent?.CompletionEvidenceKind,
            StopConfirmPending = intent?.TimeoutStopRequestedAtUtc is not null ||
                                 intent?.PauseRequestedAtUtc is not null,
            ResultStabilizing         = intent?.StabilityObservedAtUtc is not null,
            ExternalStopObservedAtUtc = row.ExternalStopObservedAtUtc,
            RunPurpose                = runRecovery?.Purpose,
            RunState                  = runRecovery?.State,
            RunReason                 = runRecovery?.Reason,
            RunObservedAtUtc          = runRecovery?.LastObservedAtUtc,
            LastSyncedAtUtc           = row.LastSyncedAtUtc,
            LastObservedCategory      = row.LastObservedCategory,
            NextObservationAtUtc      = row.NextObservationAtUtc,
            TorrentMissingAtUtc       = row.TorrentMissingAtUtc,
            AttemptCount              = row.AttemptCount,
            DownloaderReady           = downloaderReady,
            PathDecisionKind          = decision?.Kind,
            PathDecisionReason        = decision?.Reason,
            PathDecisionRelatedTaskId = decision?.RelatedTaskId,
            PathDecisionRelatedNaming = decision?.RelatedTaskId is { } decisionRelatedId
                ? relatedNames.GetValueOrDefault(decisionRelatedId)
                : null,
            HasPendingFileMoves = row.HasPendingFileMoves,
            HasTorrentFile      = row.HasTorrentFile
        };
    }

    private sealed record TaskSummaryRow(
        Guid                        Id,
        Guid?                       FeedItemId,
        string                      InfoHash,
        string?                     TorrentName,
        int?                        SubjectId,
        string?                     SubjectName,
        decimal?                    Episode,
        string?                     NamingIngredients,
        int                         Version,
        DownloadTaskStatus          Status,
        bool                        IsUserPaused,
        bool                        IsSystemPaused,
        double?                     Progress,
        long?                       TotalSize,
        string                      NamingSnapshot,
        string?                     SiteSource,
        string?                     FailedStep,
        string?                     Error,
        DateTimeOffset              CreatedAtUtc,
        DateTimeOffset?             SubmittedAtUtc,
        DateTimeOffset?             CompletedAtUtc,
        Guid?                       ReplacesTaskId,
        Guid?                       ReplacedByTaskId,
        DownloadPreparationStage    PreparationStage,
        string?                     ArchiveReview,
        DownloadIsolationState      IsolationState,
        string?                     VerificationIntent,
        DateTimeOffset?             ExternalStopObservedAtUtc,
        string?                     RunRecovery,
        DateTimeOffset?             LastSyncedAtUtc,
        QbittorrentTorrentCategory? LastObservedCategory,
        DateTimeOffset?             NextObservationAtUtc,
        DateTimeOffset?             TorrentMissingAtUtc,
        int                         AttemptCount,
        string?                     PathDecision,
        bool                        HasPendingFileMoves,
        bool                        HasTorrentFile);

    public static bool DefaultSortDescending(DownloadTaskSortColumn column) => column switch
    {
        DownloadTaskSortColumn.Version   => true,
        DownloadTaskSortColumn.CreatedAt => true,
        _                                => false
    };

    private static SortKey BuildSortKey(
        Guid                 id,
        string?              subjectName,
        string?              namingSnapshot,
        string?              feedTitle,
        decimal?             episode,
        string?              group,
        string?              language,
        int                  version,
        DateTimeOffset       createdAtUtc,
        SelectionRuleConfig? rules)
    {
        var animeName = !string.IsNullOrWhiteSpace(subjectName)    ? subjectName :
                        !string.IsNullOrWhiteSpace(namingSnapshot) ? namingSnapshot :
                        !string.IsNullOrWhiteSpace(feedTitle)      ? feedTitle : string.Empty;

        var groupRank    = group    is null ? int.MaxValue : FindGroupRank(group, rules);
        var languageRank = language is null ? int.MaxValue : FindLanguageRank(language, rules);
        return new SortKey(id, animeName, episode, group, groupRank, language, languageRank, version, createdAtUtc);
    }

    private static int FindGroupRank(string group, SelectionRuleConfig? rules)
    {
        if (rules is null) return int.MaxValue;

        if (rules.Mode == SelectionMode.Independent)
        {
            for (var index = 0; index < rules.GroupOrder.Count; index++)
                if (string.Equals(rules.GroupOrder[index], group, StringComparison.OrdinalIgnoreCase))
                    return index;

            return int.MaxValue;
        }

        var rank = 0;
        foreach (var entry in rules.CombinedEntries)
        {
            if (entry.Group is null) continue;
            if (string.Equals(entry.Group, group, StringComparison.OrdinalIgnoreCase)) return rank;
            rank++;
        }

        return int.MaxValue;
    }

    private static int FindLanguageRank(string languageText, SelectionRuleConfig? rules)
    {
        if (rules is null || !Enum.TryParse<EnumLanguage>(languageText, ignoreCase: true, out var language))
            return int.MaxValue;

        if (rules.Mode == SelectionMode.Independent)
        {
            for (var index = 0; index < rules.LanguageOrder.Count; index++)
                if (LanguageComposition.Matches(rules.LanguageOrder[index], language, rules.LanguageMatch))
                    return index;

            return int.MaxValue;
        }

        var rank = 0;
        foreach (var entry in rules.CombinedEntries)
        {
            if (entry.Language is null) continue;
            if (LanguageComposition.Matches(entry.Language.Value, language, rules.LanguageMatch)) return rank;
            rank++;
        }

        return int.MaxValue;
    }

    private sealed record SortKey(
        Guid           Id,
        string         AnimeName,
        decimal?       Episode,
        string?        Group,
        int            GroupRank,
        string?        Language,
        int            LanguageRank,
        int            Version,
        DateTimeOffset CreatedAtUtc);

    private sealed class SortKeyComparer : IComparer<SortKey>
    {
        private static readonly DownloadTaskSortColumn[] DefaultOrder =
        [
            DownloadTaskSortColumn.AnimeName,
            DownloadTaskSortColumn.Episode,
            DownloadTaskSortColumn.SubtitleGroup,
            DownloadTaskSortColumn.Language,
            DownloadTaskSortColumn.Version,
            DownloadTaskSortColumn.CreatedAt
        ];

        private readonly (DownloadTaskSortColumn Column, bool Descending)[] _steps;

        public SortKeyComparer(
            DownloadTaskSortColumn primaryColumn, bool? primaryDescending, SelectionRuleConfig? _)
        {
            var steps = new List<(DownloadTaskSortColumn, bool)>(DefaultOrder.Length)
            {
                (primaryColumn, primaryDescending ?? DefaultSortDescending(primaryColumn))
            };
            foreach (var column in DefaultOrder)
                if (column != primaryColumn)
                    steps.Add((column, DefaultSortDescending(column)));

            _steps = [.. steps];
        }

        public int Compare(SortKey? left, SortKey? right)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (left is null) return -1;
            if (right is null) return 1;

            foreach (var (column, descending) in _steps)
            {
                var cmp = CompareColumn(left, right, column, descending);
                if (cmp != 0) return cmp;
            }

            return right.Id.CompareTo(left.Id);
        }

        private static int CompareColumn(
            SortKey left, SortKey right, DownloadTaskSortColumn column, bool descending)
        {
            var cmp = column switch
            {
                DownloadTaskSortColumn.AnimeName => CompareNullableString(left.AnimeName, right.AnimeName, descending),
                DownloadTaskSortColumn.Episode   => CompareNullableDecimal(left.Episode, right.Episode, descending),
                DownloadTaskSortColumn.SubtitleGroup =>
                    CompareRankedText(left.Group, left.GroupRank, right.Group, right.GroupRank, descending),
                DownloadTaskSortColumn.Language =>
                    CompareRankedText(left.Language, left.LanguageRank, right.Language, right.LanguageRank, descending),
                DownloadTaskSortColumn.Version   => Flip(left.Version.CompareTo(right.Version), descending),
                DownloadTaskSortColumn.CreatedAt => Flip(left.CreatedAtUtc.CompareTo(right.CreatedAtUtc), descending),
                _                                => 0
            };
            return cmp;
        }

        private static int CompareNullableString(string left, string right, bool descending)
        {
            if (left.Length == 0 && right.Length == 0) return 0;
            if (left.Length == 0) return 1;
            if (right.Length == 0) return -1;
            return Flip(StringComparer.OrdinalIgnoreCase.Compare(left, right), descending);
        }

        private static int CompareNullableDecimal(decimal? left, decimal? right, bool descending)
        {
            if (left is null && right is null) return 0;
            if (left is null) return 1;
            if (right is null) return -1;
            return Flip(left.Value.CompareTo(right.Value), descending);
        }

        private static int CompareRankedText(
            string? leftText, int leftRank, string? rightText, int rightRank, bool descending)
        {
            if (leftText is null && rightText is null) return 0;
            if (leftText is null) return 1;
            if (rightText is null) return -1;

            var rankCmp = leftRank.CompareTo(rightRank);
            var cmp     = rankCmp != 0 ? rankCmp : StringComparer.OrdinalIgnoreCase.Compare(leftText, rightText);
            return Flip(cmp, descending);
        }

        private static int Flip(int cmp, bool descending) => descending ? -cmp : cmp;
    }
}
