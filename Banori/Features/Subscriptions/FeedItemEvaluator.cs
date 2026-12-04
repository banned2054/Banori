using Banned.AniParser;
using Banned.AniParser.Models;
using Banned.AniParser.Models.Enums;
using Banori.Core.Rules;
using Banori.Core.Rules.Selection;
using Banori.Core.Subjects;
using Banori.Core.Torrents;
using Banori.Data;
using Banori.Features.Anime;
using Banori.Features.Downloads;
using Banori.Integrations;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;

namespace Banori.Features.Subscriptions;

/// <summary>
///     条目评估：解析标题、关联 Subject、集数修正、硬性过滤与命名预览，并把结果写回条目。
///     评估只决定“解析与合格性”（FeedItemStatus），组内胜负由批量择优（CandidateSelectionService）决定。
///     后台刷新与人工指定 Subject 重评共用同一条链路；人工重评在评估完成后触发受影响组的重选。
/// </summary>
public sealed class FeedItemEvaluator(
    IDbContextFactory<ApplicationDbContext> dbContextFactory,
    ISubjectLinkResolver                    subjectLinkResolver,
    SubjectMetadataCache                    subjectCache,
    AniParser                               parser,
    ISelectionRuleProvider                  ruleProvider,
    CandidateEligibilityPolicy              eligibilityPolicy,
    SubjectEpisodeCorrectionPolicy          correctionPolicy,
    ReleaseNamePreviewPolicy                namingPolicy,
    NamingTemplateStore                     namingTemplateStore,
    CandidateSelectionService               selectionService,
    TimeProvider                            timeProvider,
    IDataProtectionProvider                 dataProtectionProvider)
{
    private readonly IDataProtector _urlProtector = FeedUrlProtection.CreateProtector(dataProtectionProvider);

    /// <summary>
    ///     评估一个已入库条目。Subject 按指定值优先、其次标题映射缓存、再次来源 feed 直接提供的
    ///     Subject（sourceSubjectId，如 AniBT 的 bgmId）、最后 Mikan 页面发现的顺序确定；
    ///     前面任一档命中时不会访问来源页面。标题映射始终记录修正前的原始 Subject，
    ///     集数修正得到的 Subject 只用于条目结果、筛选与命名。
    /// </summary>
    public async Task EvaluateAsync(Guid              itemId, int? requestedSubjectId,
                                    CancellationToken cancellationToken = default,
                                    int?              sourceSubjectId   = null)
    {
        var item = await LoadItemAsync(itemId, cancellationToken);

        // 订阅来源按解密后的实际 RSS 地址主机判定（mikanani.me/anibt.net），密文绝不能进入命名快照。
        // 解密失败或未知主机归 (unknown)，与上传未命中的 other 分域，不与旧行 legacy 混用。
        var feedUrl     = FeedUrlProtection.TryUnprotectUrl(_urlProtector, item.FeedUrlProtected);
        var feedSite    = TorrentSiteSource.FromFeedUrl(feedUrl);
        var sourceScope = SourceScopes.FromFeedUrl(feedUrl);

        var parsed = parser.Parse(item.Title);
        if (parsed is null)
        {
            await SaveAnalysisAsync(itemId,
                                    new FeedItemAnalysis
                                    {
                                        Status         = FeedItemStatus.NeedsReview,
                                        Reason         = "AniParser 无法识别该标题。",
                                        EvaluatedAtUtc = timeProvider.GetUtcNow()
                                    },
                                    cancellationToken, sourceScope);
            return;
        }

        var normalizedTitle = TitleNormalizer.Normalize(parsed.Title);
        var subjectId       = requestedSubjectId;
        if (subjectId is null && normalizedTitle.Length > 0)
            subjectId = await FindSubjectIdByTitleAsync(normalizedTitle, cancellationToken);

        subjectId ??= sourceSubjectId;

        if (subjectId is null && Uri.TryCreate(item.Link, UriKind.Absolute, out var link))
            subjectId = await subjectLinkResolver.ResolveSubjectIdAsync(link, item.SubscriptionProxyId,
                                                                        cancellationToken);

        if (subjectId is null)
        {
            await SaveParsedNeedsReviewAsync(itemId, parsed, "未能关联 Bangumi Subject，需要人工指定。",
                                             cancellationToken, sourceScope : sourceScope);
            return;
        }

        await EvaluateWithSubjectAsync(itemId, parsed, subjectId.Value, normalizedTitle,
                                       item.PublishedAtUtc, item.StableId, feedSite, sourceScope,
                                       saveTitleMapping : normalizedTitle.Length > 0, cancellationToken);
    }

    /// <summary>
    ///     使用当前版本 AniParser 与自动 Subject 关联重新评估单条条目（无需人工指定 Subject）。
    ///     评估通过后触发受影响单集组的重选或多集合集的逐集裁决下载登记。
    /// </summary>
    public async Task<FeedItemReevaluateResult> ReevaluateAsync(
        Guid itemId, CancellationToken cancellationToken = default)
    {
        var before = await LoadItemAsync(itemId, cancellationToken);
        await EvaluateAsync(itemId, before.SubscriptionFixedSubjectId ?? before.SubjectId, cancellationToken);
        var after = await FinalizeManualReevaluationAsync(before, itemId, cancellationToken);
        return new FeedItemReevaluateResult(after.Status, after.Reason);
    }

    /// <summary>批量重新评估全部待处理条目（NeedsReview 与 Failed）；单条异常不中断整批。</summary>
    public async Task<FeedItemBatchReevaluateResult> ReevaluateAllNeedsAttentionAsync(
        CancellationToken cancellationToken = default)
    {
        List<Guid> ids;
        await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            ids = await db.FeedItems.AsNoTracking()
                          .Where(item => item.Status == FeedItemStatus.NeedsReview ||
                                         item.Status == FeedItemStatus.Failed)
                          .Select(item => item.Id)
                          .ToListAsync(cancellationToken);
        }

        var resolved = 0;
        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var result = await ReevaluateAsync(id, cancellationToken);
                if (result.Resolved) resolved++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 单条异常留在待处理中，继续处理剩余条目。
            }
        }

        return new FeedItemBatchReevaluateResult(ids.Count, resolved, ids.Count - resolved);
    }

    /// <summary>
    ///     人工指定 Subject 后重新评估的入口，与刷新评估使用完全相同的规则。
    ///     评估完成后触发受影响组的重选或合集下载登记：条目改组时旧组与新组都重选，
    ///     即使原条目不再出现在最新 RSS 中，旧组的优胜变化也会正确落库。
    /// </summary>
    public async Task ReevaluateAsync(Guid itemId, int subjectId, CancellationToken cancellationToken = default)
    {
        if (subjectId < 1) throw new ArgumentOutOfRangeException(nameof(subjectId));

        var before = await LoadItemAsync(itemId, cancellationToken);
        await EvaluateAsync(itemId, subjectId, cancellationToken);
        await FinalizeManualReevaluationAsync(before, itemId, cancellationToken);
    }

    /// <summary>
    ///     人工补录/修正待处理条目的核心元数据（Bangumi ID、单集/多集、集数或起止集数、字幕组、字幕语言）
    ///     并立即重新评估；通过后直接走同集择优或合集逐集裁决登记下载。
    ///     其余技术字段（分辨率等）优先沿用当前 AniParser 解析结果，解析失败时回退已有记录与标题特征。
    /// </summary>
    public async Task<FeedItemReevaluateResult> ApplyManualOverrideAndReevaluateAsync(
        Guid itemId, FeedItemManualOverride manual, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manual);
        if (manual.SubjectId is not { } subjectId || subjectId < 1)
            throw new ArgumentException("请填写有效的 Bangumi Subject ID（正整数）。", nameof(manual));

        if (manual.IsMultipleEpisode)
        {
            if (manual.StartEpisode is not { } start || start < 1 ||
                manual.EndEpisode   is not { } end   || end   < start)
                throw new ArgumentException("请填写有效的合集起止集数（起始集数至少为 1，且结束集数不能小于起始集数）。",
                                            nameof(manual));
        }
        else
        {
            if (manual.Episode is not { } episode || episode < 0)
                throw new ArgumentException("请填写有效的集数（不能小于 0）。", nameof(manual));
        }

        var before      = await LoadItemAsync(itemId, cancellationToken);
        var feedUrl     = FeedUrlProtection.TryUnprotectUrl(_urlProtector, before.FeedUrlProtected);
        var feedSite    = TorrentSiteSource.FromFeedUrl(feedUrl);
        var sourceScope = SourceScopes.FromFeedUrl(feedUrl);

        var parsedFromTitle = parser.Parse(before.Title);
        var parsed          = BuildOverriddenParseResult(before, parsedFromTitle, manual);
        var normalizedTitle = parsedFromTitle is null
            ? string.Empty
            : TitleNormalizer.Normalize(parsedFromTitle.Title);

        await EvaluateWithSubjectAsync(itemId, parsed, subjectId, normalizedTitle,
                                       before.PublishedAtUtc, before.StableId, feedSite, sourceScope,
                                       saveTitleMapping : normalizedTitle.Length > 0, cancellationToken);

        var after = await FinalizeManualReevaluationAsync(before, itemId, cancellationToken);
        return new FeedItemReevaluateResult(after.Status, after.Reason);
    }

    /// <summary>人工忽略待处理条目：标记为已拒绝并写明原因，从总览待处理列表中移除。</summary>
    public async Task IgnoreAsync(Guid itemId, CancellationToken cancellationToken = default)
    {
        await using var db   = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var             item = await db.FeedItems.SingleOrDefaultAsync(value => value.Id == itemId, cancellationToken)
                            ?? throw new KeyNotFoundException("找不到指定条目。");
        item.Status           = FeedItemStatus.Rejected;
        item.DecisionStatus   = ReleaseDecisionStatus.Rejected;
        item.SelectionOutcome = SelectionOutcome.None;
        item.Reason           = "已人工忽略。";
        item.EvaluatedAtUtc   = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<ItemSnapshot> FinalizeManualReevaluationAsync(
        ItemSnapshot before, Guid itemId, CancellationToken cancellationToken)
    {
        var after = await LoadItemAsync(itemId, cancellationToken);

        var keys = new List<SelectionGroupKey>();
        if (BuildGroupKey(before) is { } previousKey && !previousKey.Equals(BuildGroupKey(after)))
            keys.Add(previousKey);
        if (BuildGroupKey(after) is { } currentKey) keys.Add(currentKey);

        // 人工重评触发的重选视为人工动作，允许重试同一优胜已失败的种子登记。
        if (keys.Count > 0)
            await selectionService.SelectAndRegisterAsync(keys, true, cancellationToken);

        if (after.Status == FeedItemStatus.Accepted &&
            string.Equals(after.MediaType, "MultipleEpisode", StringComparison.Ordinal))
            await selectionService.RegisterCollectionItemsAsync([itemId], cancellationToken);

        return await LoadItemAsync(itemId, cancellationToken);
    }

    private static ParseResult BuildOverriddenParseResult(
        ItemSnapshot item, ParseResult? parsedFromTitle, FeedItemManualOverride manual)
    {
        var baseResult = parsedFromTitle ?? new ParseResult
        {
            Title   = item.ParsedTitle ?? item.Title,
            Version = item.Version > 0 ? item.Version : 1
        };
        var resolution = manual.Resolution ??
                         (baseResult.Resolution != EnumResolution.Unknown
                             ? baseResult.Resolution
                             : InferResolution(item.Resolution, item.Title));
        var baseMediaType = parsedFromTitle?.MediaType ??
                            (Enum.TryParse<EnumMediaType>(item.MediaType, true, out var existingMedia)
                                ? existingMedia
                                : EnumMediaType.SingleEpisode);
        var mediaType = manual.IsMultipleEpisode
            ? EnumMediaType.MultipleEpisode
            : baseMediaType == EnumMediaType.MultipleEpisode
                ? EnumMediaType.SingleEpisode
                : baseMediaType;
        var language = manual.Language ??
                       (baseResult.Language != EnumLanguage.None
                           ? baseResult.Language
                           : Enum.TryParse<EnumLanguage>(item.Language, true, out var existingLanguage)
                               ? existingLanguage
                               : EnumLanguage.None);
        return new ParseResult
        {
            Title         = baseResult.Title,
            MediaType     = mediaType,
            Episode       = manual.IsMultipleEpisode ? null : manual.Episode,
            StartEpisode  = manual.IsMultipleEpisode ? manual.StartEpisode : null,
            EndEpisode    = manual.IsMultipleEpisode ? manual.EndEpisode : null,
            Version       = baseResult.Version,
            Group         = string.IsNullOrWhiteSpace(manual.Group) ? string.Empty : manual.Group.Trim(),
            GroupType     = baseResult.GroupType,
            Language      = language,
            SubtitleType  = baseResult.SubtitleType,
            Resolution    = resolution,
            Source        = baseResult.Source,
            WebSource     = baseResult.WebSource,
            VideoCodec    = baseResult.VideoCodec,
            AudioCodec    = baseResult.AudioCodec,
            ColorBitDepth = baseResult.ColorBitDepth
        };
    }

    private static EnumResolution InferResolution(string? storedResolution, string title)
    {
        if (Enum.TryParse<EnumResolution>(storedResolution, true, out var parsed) && parsed != EnumResolution.Unknown)
            return parsed;

        if (Regex.IsMatch(title, @"(?i)(?:2160p|4k|uhd)")) return EnumResolution.R4K;
        if (Regex.IsMatch(title, @"(?i)(?:1440p|2k)")) return EnumResolution.R2K;
        if (Regex.IsMatch(title, @"(?i)1080p")) return EnumResolution.R1080P;
        if (Regex.IsMatch(title, @"(?i)720p")) return EnumResolution.R720P;
        if (Regex.IsMatch(title, @"(?i)480p")) return EnumResolution.R480P;
        return EnumResolution.Unknown;
    }

    private async Task EvaluateWithSubjectAsync(Guid              itemId,           ParseResult parsed, int subjectId,
                                                string            normalizedTitle,  DateTimeOffset? publishedAtUtc,
                                                string            stableId,         string? feedSite,
                                                string            sourceScope,      bool saveTitleMapping,
                                                CancellationToken cancellationToken)
    {
        var isMultiple = parsed.MediaType == EnumMediaType.MultipleEpisode;
        if (isMultiple)
        {
            if (parsed.StartEpisode is not { } start || start < 1 ||
                parsed.EndEpisode   is not { } end   || end   < start)
            {
                var storedSubjectId = await TryCacheSubjectAsync(subjectId, normalizedTitle, saveTitleMapping,
                                                                 cancellationToken);
                await SaveParsedNeedsReviewAsync(itemId, parsed, "未能识别合集起止集数，需要人工确认。",
                                                 cancellationToken, storedSubjectId, sourceScope);
                return;
            }

            SubjectMetadata collectionSubject;
            try
            {
                collectionSubject = await subjectCache.EnsureAsync(subjectId, cancellationToken);
                if (saveTitleMapping && normalizedTitle.Length > 0)
                    await subjectCache.SaveTitleMappingAsync(normalizedTitle, subjectId, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                await SaveParsedNeedsReviewAsync(itemId, parsed, "读取 Bangumi Subject 失败，可稍后重新评估。",
                                                 cancellationToken, sourceScope : sourceScope);
                return;
            }

            var collectionConfig = await ruleProvider.GetAsync(cancellationToken);
            var collectionCandidate = new EpisodeCandidate
            {
                FeedItemId     = itemId,
                SubjectId      = collectionSubject.Id,
                MediaType      = parsed.MediaType.ToString(),
                Episode        = 0,
                Group          = parsed.Group ?? string.Empty,
                Language       = parsed.Language,
                Resolution     = parsed.Resolution,
                Version        = parsed.Version,
                PublishedAtUtc = publishedAtUtc,
                StableId       = stableId
            };
            var collectionEligibility = eligibilityPolicy.Evaluate(collectionCandidate, collectionConfig);
            var collectionStatus      = MapStatus(collectionEligibility.Status);
            var collectionDecision    = MapDecisionStatus(collectionEligibility.Status);
            var collectionPreference = string.IsNullOrWhiteSpace(parsed.Group)
                ? parsed.Language.ToString()
                : parsed.Group;
            var episodeText        = ReleaseNamePreviewPolicy.FormatEpisodeText(parsed)!;
            var collectionTemplate = await namingTemplateStore.GetCollectionTemplateAsync(cancellationToken);
            var collectionIngredients = NamingIngredientsComposer.Compose(parsed, episodeText, collectionPreference,
                                                                          feedSite, collectionSubject.Id,
                                                                          collectionSubject.Name,
                                                                          collectionSubject.NameCn,
                                                                          collectionSubject.Platform,
                                                                          collectionSubject.AirDate);
            var collectionPreview = namingPolicy.Create(collectionIngredients with { Template = collectionTemplate });

            await SaveAnalysisAsync(itemId,
                                    CreateAnalysis(parsed, collectionStatus, collectionSubject.Id,
                                                   collectionSubject.DisplayName, collectionDecision,
                                                   collectionPreference, collectionEligibility.Reason,
                                                   collectionPreview, null, collectionIngredients.ToJson()),
                                    cancellationToken, sourceScope);
            return;
        }

        if (parsed.Episode is null)
        {
            var storedSubjectId = await TryCacheSubjectAsync(subjectId, normalizedTitle, saveTitleMapping,
                                                             cancellationToken);
            await SaveParsedNeedsReviewAsync(itemId, parsed, "未能识别集数，需要人工确认。",
                                             cancellationToken, storedSubjectId, sourceScope);
            return;
        }

        var correction = correctionPolicy.Apply(subjectId, parsed.Episode.Value);
        if (correction.SubjectId is null)
        {
            await SaveParsedNeedsReviewAsync(itemId, parsed, "Subject 修正规则未得到有效 Subject。",
                                             cancellationToken, sourceScope : sourceScope);
            return;
        }

        SubjectMetadata subject;
        try
        {
            subject = await subjectCache.EnsureAsync(correction.SubjectId.Value, cancellationToken);
            if (correction.SubjectId.Value != subjectId)
                // 标题映射指向修正前的原始 Subject，其元数据一并落库以满足映射外键。
                await subjectCache.EnsureAsync(subjectId, cancellationToken);

            if (saveTitleMapping && normalizedTitle.Length > 0)
                await subjectCache.SaveTitleMappingAsync(normalizedTitle, subjectId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            await SaveParsedNeedsReviewAsync(itemId, parsed, "读取 Bangumi Subject 失败，可稍后重新评估。",
                                             cancellationToken, sourceScope : sourceScope);
            return;
        }

        // 硬性过滤只判定是否允许参与同集竞争；排名较低的字幕组或语言不在此提前排除，
        // 由批量择优统一比较。条目状态因此只表达“合格性”，不再是最终下载选择。
        var config = await ruleProvider.GetAsync(cancellationToken);
        var candidate = new EpisodeCandidate
        {
            FeedItemId     = itemId,
            SubjectId      = subject.Id,
            MediaType      = parsed.MediaType.ToString(),
            Episode        = correction.Episode,
            Group          = parsed.Group ?? string.Empty,
            Language       = parsed.Language,
            Resolution     = parsed.Resolution,
            Version        = parsed.Version,
            PublishedAtUtc = publishedAtUtc,
            StableId       = stableId
        };
        var eligibility    = eligibilityPolicy.Evaluate(candidate, config);
        var status         = MapStatus(eligibility.Status);
        var decisionStatus = MapDecisionStatus(eligibility.Status);
        // 命名后缀优先用字幕组名；同一规则下优胜确定时的命名快照与该预览一致。
        var preference       = string.IsNullOrWhiteSpace(parsed.Group) ? parsed.Language.ToString() : parsed.Group;
        var correctionReason = correction.Reason == "未应用集数修正规则。" ? string.Empty : $" {correction.Reason}";
        // 命名模板的 {source} 令牌取订阅 RSS 地址判定的来源站点（mikan/anibt），未知来源不渲染。
        var siteSource     = feedSite;
        var namingTemplate = await namingTemplateStore.GetAsync(cancellationToken);
        // 预览按当前模板实时渲染，命名要素不保存模板快照，仅保留 AniParser 与 Bangumi 字段。
        var ingredients = NamingIngredientsComposer.Compose(parsed,
                                                            ReleaseNamePreviewPolicy.FormatEpisodeText(correction.Episode),
                                                            preference, siteSource, subject.Id, subject.Name, subject.NameCn,
                                                            subject.Platform, subject.AirDate);
        var namingPreview = namingPolicy.Create(ingredients with { Template = namingTemplate });

        await SaveAnalysisAsync(itemId,
                                CreateAnalysis(parsed, status, subject.Id, subject.DisplayName,
                                               decisionStatus, preference,
                                               eligibility.Reason + correctionReason, namingPreview,
                                               correction.Episode, ingredients.ToJson()),
                                cancellationToken, sourceScope);
    }

    private static FeedItemStatus MapStatus(EligibilityStatus status) => status switch
    {
        EligibilityStatus.Eligible   => FeedItemStatus.Accepted,
        EligibilityStatus.Ineligible => FeedItemStatus.Rejected,
        _                            => FeedItemStatus.NeedsReview
    };

    private static ReleaseDecisionStatus MapDecisionStatus(EligibilityStatus status) => status switch
    {
        EligibilityStatus.Eligible   => ReleaseDecisionStatus.Accepted,
        EligibilityStatus.Ineligible => ReleaseDecisionStatus.Rejected,
        _                            => ReleaseDecisionStatus.NeedsReview
    };

    private async Task<ItemSnapshot> LoadItemAsync(Guid itemId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.FeedItems.AsNoTracking()
                       .Where(value => value.Id == itemId)
                       .Select(value => new ItemSnapshot(value.Id, value.Title, value.ParsedTitle, value.Link,
                                                         value.Status, value.Reason, value.SubjectId,
                                                         value.Subscription.FixedSubjectId, value.MediaType,
                                                         value.Episode, value.Version, value.Language, value.Resolution,
                                                         value.PublishedAtUtc, value.StableId,
                                                         value.Subscription.ProxyId,
                                                         value.Subscription.FeedUrlProtected, value.SourceScope))
                       .SingleOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException("找不到指定条目。");
    }

    /// <summary>由条目快照推导同集分组键；未关联 Subject、缺集数或多集合集不成组。</summary>
    private static SelectionGroupKey? BuildGroupKey(ItemSnapshot item)
    {
        if (item.SubjectId is null || item.MediaType is null || item.Episode is null) return null;
        if (string.Equals(item.MediaType, "MultipleEpisode", StringComparison.Ordinal)) return null;

        return new SelectionGroupKey(item.SubjectId.Value, item.MediaType, item.Episode.Value, item.SourceScope);
    }

    private async Task<int?> TryCacheSubjectAsync(int subjectId, string normalizedTitle, bool saveTitleMapping,
                                                  CancellationToken cancellationToken)
    {
        try
        {
            var subject = await subjectCache.EnsureAsync(subjectId, cancellationToken);
            if (saveTitleMapping && normalizedTitle.Length > 0)
                await subjectCache.SaveTitleMappingAsync(normalizedTitle, subjectId, cancellationToken);
            return subject.Id;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private FeedItemAnalysis CreateAnalysis(ParseResult parsed,      FeedItemStatus status, int? subjectId,
                                            string?     subjectName, ReleaseDecisionStatus? decisionStatus,
                                            string?     preference,  string reason, string? namingPreview,
                                            decimal?    episode,     string? namingIngredients = null) => new()
    {
        Status            = status,
        ParsedTitle       = parsed.Title,
        MediaType         = parsed.MediaType.ToString(),
        Episode           = episode,
        StartEpisode      = parsed.StartEpisode,
        EndEpisode        = parsed.EndEpisode,
        Version           = parsed.Version,
        Group             = parsed.Group,
        GroupType         = parsed.GroupType.ToString(),
        Language          = parsed.Language.ToString(),
        SubtitleType      = parsed.SubtitleType.ToString(),
        Resolution        = parsed.Resolution.ToString(),
        Source            = parsed.Source.ToString(),
        WebSource         = parsed.WebSource,
        VideoCodec        = parsed.VideoCodec,
        AudioCodec        = parsed.AudioCodec,
        ColorBitDepth     = parsed.ColorBitDepth,
        SubjectId         = subjectId,
        SubjectName       = subjectName,
        DecisionStatus    = decisionStatus,
        Preference        = preference,
        Reason            = reason,
        NamingPreview     = namingPreview,
        NamingIngredients = namingIngredients,
        EvaluatedAtUtc    = timeProvider.GetUtcNow()
    };

    private Task SaveParsedNeedsReviewAsync(
        Guid itemId, ParseResult parsed, string reason, CancellationToken cancellationToken,
        int? subjectId = null, string? sourceScope = null) =>
        SaveAnalysisAsync(itemId,
                          CreateAnalysis(parsed, FeedItemStatus.NeedsReview, subjectId, null, null, null, reason, null,
                                         parsed.Episode), cancellationToken, sourceScope);

    private async Task<int?> FindSubjectIdByTitleAsync(string normalizedTitle, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.SubjectTitleMappings.AsNoTracking()
                       .Where(item => item.NormalizedTitle == normalizedTitle)
                       .Select(item => (int?)item.SubjectId)
                       .SingleOrDefaultAsync(cancellationToken);
    }

    private async Task SaveAnalysisAsync(
        Guid itemId, FeedItemAnalysis analysis, CancellationToken cancellationToken, string? sourceScope = null)
    {
        await using var db   = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var             item = await db.FeedItems.SingleAsync(value => value.Id == itemId, cancellationToken);
        item.Status            = analysis.Status;
        item.ParsedTitle       = analysis.ParsedTitle;
        item.MediaType         = analysis.MediaType;
        item.Episode           = analysis.Episode;
        item.StartEpisode      = analysis.StartEpisode;
        item.EndEpisode        = analysis.EndEpisode;
        item.Version           = analysis.Version;
        item.Group             = analysis.Group;
        item.GroupType         = analysis.GroupType;
        item.Language          = analysis.Language;
        item.SubtitleType      = analysis.SubtitleType;
        item.Resolution        = analysis.Resolution;
        item.Source            = analysis.Source;
        item.WebSource         = analysis.WebSource;
        item.VideoCodec        = analysis.VideoCodec;
        item.AudioCodec        = analysis.AudioCodec;
        item.ColorBitDepth     = analysis.ColorBitDepth;
        item.SubjectId         = analysis.SubjectId;
        item.DecisionStatus    = analysis.DecisionStatus;
        item.Preference        = analysis.Preference;
        item.Reason            = analysis.Reason;
        item.NamingPreview     = analysis.NamingPreview;
        item.NamingIngredients = analysis.NamingIngredients;
        item.EvaluatedAtUtc    = analysis.EvaluatedAtUtc;
        // 来源作用域与集数、状态同事务落库：后续预选与登记按该来源分域，不再重复解密订阅地址。
        if (sourceScope is not null) item.SourceScope = sourceScope;
        // 条目重新评估后不再合格时，旧的组内落选标记已失去意义，清除以免详情页误导；
        // 仍合格的条目保留原值，等待组内重选更新为优胜或落选。
        item.SelectionOutcome = analysis.Status == FeedItemStatus.Accepted
            ? item.SelectionOutcome
            : SelectionOutcome.None;
        await db.SaveChangesAsync(cancellationToken);
    }

    private sealed record ItemSnapshot(
        Guid            Id,
        string          Title,
        string?         ParsedTitle,
        string?         Link,
        FeedItemStatus  Status,
        string          Reason,
        int?            SubjectId,
        int?            SubscriptionFixedSubjectId,
        string?         MediaType,
        decimal?        Episode,
        int             Version,
        string?         Language,
        string?         Resolution,
        DateTimeOffset? PublishedAtUtc,
        string          StableId,
        Guid?           SubscriptionProxyId,
        string?         FeedUrlProtected,
        string          SourceScope);
}
