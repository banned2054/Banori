using Banned.AniParser;
using Banned.Qbittorrent;
using Banned.Qbittorrent.Exceptions;
using Banned.Qbittorrent.Models;
using Banned.Qbittorrent.Models.Application;
using Banori.Core.Downloads;
using Banori.Core.Rules;
using Banori.Core.Subjects;
using Banori.Core.Torrents;
using Banori.Data;
using Banori.Features.Downloads;
using Banori.Integrations.Qbittorrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using System.Net;
using System.Text;
using DownloadFileKind = Banori.Features.Downloads.DownloadFileKind;

namespace Banori.Tests.Downloads;

public sealed class DownloadFileServiceTests
{
    [Fact]
    public async Task Initialize_MatchesOriginalPathsRegardlessOfRemoteIndicesOrResponseOrder()
    {
        const string    first  = "Original/【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv";
        const string    second = "Original/【喵萌奶茶屋】[Test Anime][02][1080p][简日双语].mkv";
        await using var h      = await Harness.Create(first["Original/".Length..], second["Original/".Length..]);
        h.Store.FileIdentities[h.Task.InfoHash] =
            [new TorrentFileSnapshot(8, second, 1025), new TorrentFileSnapshot(19, first, 1024)];
        await h.Service.InitializeAsync(h.Task.Id);
        var view = await h.Service.ListAsync(h.Task.Id);
        Assert.Equal(first, view.Files.Single(file => file.OriginalPath  == first).CurrentPath);
        Assert.Equal(second, view.Files.Single(file => file.OriginalPath == second).CurrentPath);
        Assert.Equal(2, view.Files.Select(file => file.Index).Distinct().Count());
        Assert.Empty(h.Store.RenameFileCalls);
    }

    [Fact]
    public async Task Initialize_PreseededExternalRenameIsRejected()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        await h.Service.InitializeAsync(h.Task.Id);
        h.Store.FileIdentities[h.Task.InfoHash][0] =
            h.Store.FileIdentities[h.Task.InfoHash][0] with { Path = "external.mkv" };
        await Assert.ThrowsAsync<DownloadFileIdentityException>(() => h.Service.InitializeAsync(h.Task.Id));
        Assert.Equal("Original/【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv",
                     (await h.Load()).Files.Single().OriginalRelativePath);
    }

    [Theory]
    [InlineData("renamed.mkv", 1024)]
    [InlineData("Original/video.mkv", 99)]
    [InlineData("original/video.mkv", 1024)]
    public async Task Initialize_UnknownPathWrongSizeOrCaseRejectsWithoutInventingOriginal(string path, long size)
    {
        await using var h = await Harness.Create("video.mkv");
        h.Store.FileIdentities[h.Task.InfoHash] = [new TorrentFileSnapshot(0, path, size)];
        await Assert.ThrowsAsync<DownloadFileIdentityException>(() => h.Service.InitializeAsync(h.Task.Id));
        Assert.Empty((await h.Load()).Files);
        Assert.Empty(h.Store.RenameFileCalls);
    }

    [Fact]
    public async Task Initialize_NormalizesRemoteSeparatorsBeforeMatching()
    {
        await using var h = await Harness.Create("Extras/notes.txt");
        h.Store.FileIdentities[h.Task.InfoHash] = [new TorrentFileSnapshot(12, "Original\\Extras\\notes.txt", 1024)];
        await h.Service.InitializeAsync(h.Task.Id);
        Assert.Equal("Original/Extras/notes.txt", (await h.Load()).Files.Single().CurrentRelativePath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Initialize_MissingOrAdditionalRemoteFileRejects(bool extra)
    {
        await using var h = await Harness.Create("video.mkv");
        if (extra) h.Store.FileIdentities[h.Task.InfoHash].Add(new TorrentFileSnapshot(90, ".pad/123", 123));
        else h.Store.FileIdentities[h.Task.InfoHash].Clear();
        await Assert.ThrowsAsync<DownloadFileIdentityException>(() => h.Service.InitializeAsync(h.Task.Id));
        Assert.Empty((await h.Load()).Files);
        Assert.Empty(h.Store.RenameFileCalls);
    }

    [Fact]
    public async Task Initialize_DuplicateNormalizedRemotePathsRejectBeforePersistingFiles()
    {
        await using var h = await Harness.Create("one.mkv", "two.mkv");
        h.Store.FileIdentities[h.Task.InfoHash] =
        [
            new TorrentFileSnapshot(7, "Original/one.mkv", 1024),
            new TorrentFileSnapshot(22, "Original\\one.mkv", 1025)
        ];
        await Assert.ThrowsAsync<DownloadFileIdentityException>(() => h.Service.InitializeAsync(h.Task.Id));
        Assert.Empty((await h.Load()).Files);
    }

    [Fact]
    public async Task Initialize_ZeroLengthReorderingPreservesExistingKeysOverridesAndOriginals()
    {
        const string    first   = "【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv";
        const string    second  = "【喵萌奶茶屋】[Test Anime][02][1080p][简日双语].mkv";
        await using var h       = await Harness.CreateWithFiles((first, 1024), ("empty.txt", 0), (second, 1024));
        var             firstId = Guid.NewGuid();
        var             emptyId = Guid.NewGuid();
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            db.DownloadTaskFiles.AddRange(new DownloadTaskFile
                                          {
                                              Id = firstId, DownloadTaskId = h.Task.Id, FileIndex = 42,
                                              OriginalRelativePath = "Original/" + first,
                                              CurrentRelativePath = "Manual/E07.mkv", Size = 1024,
                                              Kind = DownloadFileKind.Anime, IsManualOverride = true,
                                              EpisodeNumberOverride = 7,
                                              AnimeRelativePathOverride = "Manual/E07.mkv",
                                              ClassificationReason = "人工分类"
                                          },
                                          new DownloadTaskFile
                                          {
                                              Id                   = emptyId, DownloadTaskId = h.Task.Id, FileIndex = 0,
                                              OriginalRelativePath = "Original/empty.txt",
                                              CurrentRelativePath  = "Original/empty.txt", Size                  = 0,
                                              Kind                 = DownloadFileKind.Seed, ClassificationReason = "未识别"
                                          });
            await db.SaveChangesAsync();
        }

        h.Store.FileIdentities[h.Task.InfoHash] =
        [
            new TorrentFileSnapshot(101, "Original/" + second, 1024),
            new TorrentFileSnapshot(88, "Original/empty.txt", 0),
            new TorrentFileSnapshot(5, "Manual/E07.mkv", 1024)
        ];
        await h.Service.InitializeAsync(h.Task.Id);
        var initialized = await h.Load();
        var firstFile   = initialized.Files.Single(file => file.Id == firstId);
        Assert.Equal(42, firstFile.FileIndex);
        Assert.Equal("Original/" + first, firstFile.OriginalRelativePath);
        Assert.Equal("Manual/E07.mkv", firstFile.CurrentRelativePath);
        Assert.True(firstFile.IsManualOverride);
        Assert.Equal(7m, firstFile.EpisodeNumberOverride);
        Assert.Equal("Manual/E07.mkv", firstFile.AnimeRelativePathOverride);
        Assert.Equal(0, initialized.Files.Single(file => file.Id               == emptyId).FileIndex);
        var added = initialized.Files.Single(file => file.OriginalRelativePath == "Original/" + second);
        Assert.Equal(1, added.FileIndex); // Lowest unused internal key, not the metadata or qB index.
        Assert.Equal(3, initialized.Files.Select(file => file.FileIndex).Distinct().Count());

        // Re-reading library metadata and a remote reindex must not rewrite legacy keys.
        h.Store.FileIdentities[h.Task.InfoHash] = h.Store.FileIdentities[h.Task.InfoHash]
                                                   .AsEnumerable().Reverse()
                                                   .Select((file, i) => file with { Index = 200 + i }).ToList();
        await h.Service.InitializeAsync(h.Task.Id);
        var reinitialized = await h.Load();
        Assert.Equal(42, reinitialized.Files.Single(file => file.Id              == firstId).FileIndex);
        Assert.Equal(0, reinitialized.Files.Single(file => file.Id               == emptyId).FileIndex);
        Assert.Equal(added.Id, reinitialized.Files.Single(file => file.FileIndex == added.FileIndex).Id);

        var edited = await h.Service.ApplyAsync(h.Task.Id, 42,
                                                new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 8));
        Assert.Equal("Media/Anime/E08.mkv", edited.Files.Single(file => file.Index == 42).CurrentPath);
        Assert.Equal("Original/" + first,
                     (await h.Load()).Files.Single(file => file.Id == firstId).OriginalRelativePath);
    }

    [Theory]
    [InlineData("Original/missing.mkv", 1024)]
    [InlineData("Original/video.mkv", 1025)]
    public async Task Initialize_PersistedOriginalPathAndSizeMustMatchMetadata(string path, long size)
    {
        await using var h = await Harness.Create("video.mkv");
        await h.Service.InitializeAsync(h.Task.Id);
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var file = await db.DownloadTaskFiles.SingleAsync();
            file.OriginalRelativePath = path;
            file.Size                 = size;
            await db.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<DownloadFileIdentityException>(() => h.Service.InitializeAsync(h.Task.Id));
        var persisted = (await h.Load()).Files.Single();
        Assert.Equal(path, persisted.OriginalRelativePath);
        Assert.Equal(size, persisted.Size);
        Assert.Empty(h.Store.RenameFileCalls);
    }

    [Fact]
    public async Task Initialize_MissingTorrentMetadataNeverInventsOriginalPath()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        await h.Update(task => task.TorrentFile = []);
        await Assert.ThrowsAsync<DownloadFileIdentityException>(() => h.Service.InitializeAsync(h.Task.Id));
        Assert.Empty((await h.Load()).Files);
    }

    [Fact]
    public async Task Initialize_MissingTorrentMetadataRecoversFromDownloaderExport()
    {
        await using var h     = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        var             bytes = h.Task.TorrentFile;
        await h.Update(task => task.TorrentFile = []);
        h.Store.ExportedTorrents[h.Task.InfoHash] = bytes;

        await h.Service.InitializeAsync(h.Task.Id);
        var restored = await h.Load();
        Assert.Equal(bytes, restored.TorrentFile);
        var file = Assert.Single(restored.Files);
        Assert.Equal("Original/【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv", file.OriginalRelativePath);
        Assert.Equal("Original/【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv", file.CurrentRelativePath);
        Assert.Single(h.Store.ExportCalls);
        Assert.Empty(h.Store.RenameFileCalls);

        var view = await h.Service.ApplyAsync(h.Task.Id, 0,
                                              new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 3));
        Assert.Equal("E03.mkv", view.Files.Single().CurrentPath);
        Assert.Single(h.Store.ExportCalls);
    }

    [Fact]
    public async Task Initialize_InvalidTorrentMetadataRecoversFromDownloaderExport()
    {
        await using var h     = await Harness.Create("video.mkv");
        var             bytes = h.Task.TorrentFile;
        await h.Update(task => task.TorrentFile = [0x69, 0x6e, 0x76]);
        h.Store.ExportedTorrents[h.Task.InfoHash] = bytes;

        await h.Service.InitializeAsync(h.Task.Id);
        var restored = await h.Load();
        Assert.Equal(bytes, restored.TorrentFile);
        Assert.Equal("Original/video.mkv", restored.Files.Single().OriginalRelativePath);
        Assert.Single(h.Store.ExportCalls);
    }

    [Fact]
    public async Task Initialize_WithValidMetadataDoesNotExport()
    {
        await using var h = await Harness.Create("video.mkv");
        await h.Service.InitializeAsync(h.Task.Id);
        await h.Service.ListAsync(h.Task.Id);
        Assert.Empty(h.Store.ExportCalls);
    }

    [Fact]
    public async Task Initialize_RecoveredMetadataIsNotExportedAgain()
    {
        await using var h     = await Harness.Create("video.mkv");
        var             bytes = h.Task.TorrentFile;
        await h.Update(task => task.TorrentFile = []);
        h.Store.ExportedTorrents[h.Task.InfoHash] = bytes;

        await h.Service.InitializeAsync(h.Task.Id);
        await h.Service.InitializeAsync(h.Task.Id);
        await h.Service.ListAsync(h.Task.Id);
        var view = await h.Service.ApplyAsync(h.Task.Id, 0,
                                              new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 2));
        Assert.Single(h.Store.ExportCalls);
        Assert.Equal("E02.mkv", view.Files.Single().CurrentPath);
    }

    [Fact]
    public async Task Initialize_RecoveryKeepsRenamedRemotePathAndOriginalIdentity()
    {
        await using var h     = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        var             bytes = h.Task.TorrentFile;
        await h.Service.ApplyAsync(h.Task.Id, 0, new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 4));
        await h.Update(task => task.TorrentFile = []);
        h.Store.ExportedTorrents[h.Task.InfoHash] = bytes;

        await h.Service.InitializeAsync(h.Task.Id);
        var recovered = await h.Load();
        Assert.Equal(bytes, recovered.TorrentFile);
        var file = recovered.Files.Single();
        Assert.Equal("Original/【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv", file.OriginalRelativePath);
        Assert.Equal("E04.mkv", file.CurrentRelativePath);
        Assert.Single(h.Store.ExportCalls);

        var view = await h.Service.ApplyAsync(h.Task.Id, 0,
                                              new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 5));
        Assert.Equal("E05.mkv", view.Files.Single().CurrentPath);
    }

    [Fact]
    public async Task Initialize_RecoveryPreservesMaterializedManualFileRecords()
    {
        await using var h        = await Harness.Create("video.mkv");
        var             manualId = Guid.NewGuid();
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            db.DownloadTaskFiles.Add(new DownloadTaskFile
            {
                Id                    = manualId, DownloadTaskId = h.Task.Id, FileIndex = 42,
                OriginalRelativePath  = "Original/video.mkv", CurrentRelativePath = "Manual/E07.mkv",
                Size                  = 1024, Kind = DownloadFileKind.Anime, IsManualOverride = true,
                EpisodeNumberOverride = 7, AnimeRelativePathOverride = "Manual/E07.mkv",
                ClassificationReason  = "人工分类"
            });
            await db.SaveChangesAsync();
        }

        h.Store.FileIdentities[h.Task.InfoHash] = [new TorrentFileSnapshot(5, "Manual/E07.mkv", 1024)];
        var bytes = h.Task.TorrentFile;
        await h.Update(task => task.TorrentFile = []);
        h.Store.ExportedTorrents[h.Task.InfoHash] = bytes;

        await h.Service.InitializeAsync(h.Task.Id);
        var recovered = await h.Load();
        Assert.Equal(bytes, recovered.TorrentFile);
        var file = Assert.Single(recovered.Files);
        Assert.Equal(manualId, file.Id);
        Assert.Equal(h.Task.Id, file.DownloadTaskId);
        Assert.Equal(42, file.FileIndex);
        Assert.True(file.IsManualOverride);
        Assert.Equal(7m, file.EpisodeNumberOverride);
        Assert.Equal("Manual/E07.mkv", file.AnimeRelativePathOverride);
        Assert.Equal("人工分类", file.ClassificationReason);
        Assert.Equal(DownloadFileKind.Anime, file.Kind);
        Assert.Equal("Original/video.mkv", file.OriginalRelativePath);
        Assert.Single(h.Store.ExportCalls);
    }

    [Fact]
    public async Task Preview_MissingMetadataRecoversWithoutDraftOrRemoteWrites()
    {
        await using var h     = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        var             bytes = h.Task.TorrentFile;
        await h.Update(task => task.TorrentFile = []);
        h.Store.ExportedTorrents[h.Task.InfoHash] = bytes;

        var preview =
            await h.Service.PreviewAsync(h.Task.Id, 0,
                                         new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 2.5m));
        Assert.Equal("/downloads/Media/Anime/E02.5.mkv", preview.TargetPath);
        var restored = await h.Load();
        Assert.Equal(bytes, restored.TorrentFile);
        Assert.Null(restored.Files.Single().EpisodeNumberOverride);
        Assert.Equal("Original/【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv",
                     restored.Files.Single().CurrentRelativePath);
        h.AssertNoRemoteWrites();
    }

    [Fact]
    public async Task Initialize_ExportedHashMismatchRejectsWithoutPersisting()
    {
        await using var h = await Harness.Create("video.mkv");
        await h.Update(task => task.TorrentFile = []);
        h.Store.ExportedTorrents[h.Task.InfoHash] = TestTorrentBytes.Create("Different Name");

        await Assert.ThrowsAsync<DownloadFileIdentityException>(() => h.Service.InitializeAsync(h.Task.Id));
        var restored = await h.Load();
        Assert.Empty(restored.TorrentFile);
        Assert.Empty(restored.Files);
        h.AssertNoRemoteWrites();
    }

    [Fact]
    public async Task Initialize_InvalidExportedContentRejectsWithoutPersisting()
    {
        await using var h = await Harness.Create("video.mkv");
        await h.Update(task => task.TorrentFile = []);
        h.Store.ExportedTorrents[h.Task.InfoHash] = [0x69, 0x6e, 0x76];

        await Assert.ThrowsAsync<DownloadFileIdentityException>(() => h.Service.InitializeAsync(h.Task.Id));
        var restored = await h.Load();
        Assert.Empty(restored.TorrentFile);
        Assert.Empty(restored.Files);
        h.AssertNoRemoteWrites();
    }

    [Fact]
    public async Task Initialize_ExportFailureWrapsDownloaderErrorInIdentityException()
    {
        await using var h = await Harness.Create("video.mkv");
        await h.Update(task => task.TorrentFile = []);
        h.Store.ExportException = new QbittorrentException("模拟导出失败");

        var exception =
            await Assert.ThrowsAsync<DownloadFileIdentityException>(() => h.Service.InitializeAsync(h.Task.Id));
        Assert.Same(h.Store.ExportException, exception.InnerException);
        var restored = await h.Load();
        Assert.Empty(restored.TorrentFile);
        Assert.Empty(restored.Files);
        h.AssertNoRemoteWrites();
    }

    [Fact]
    public async Task Initialize_UnsupportedExportPropagatesWithoutPersisting()
    {
        await using var h = await Harness.Create("video.mkv");
        await h.Update(task => task.TorrentFile = []);
        h.Store.ExportUnsupported = true;

        await Assert.ThrowsAsync<NotSupportedException>(() => h.Service.InitializeAsync(h.Task.Id));
        var restored = await h.Load();
        Assert.Empty(restored.TorrentFile);
        Assert.Empty(restored.Files);
        h.AssertNoRemoteWrites();
    }

    [Fact]
    public async Task Initialize_CanceledExportPropagatesCancellationWithoutPersisting()
    {
        await using var h = await Harness.Create("video.mkv");
        await h.Update(task => task.TorrentFile = []);
        h.Store.ExportException = new OperationCanceledException("模拟导出被取消");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Service.InitializeAsync(h.Task.Id));
        var restored = await h.Load();
        Assert.Empty(restored.TorrentFile);
        Assert.Empty(restored.Files);
        h.AssertNoRemoteWrites();
    }

    [Fact]
    public async Task Initialize_PreCanceledTokenLeavesTaskUntouched()
    {
        await using var h     = await Harness.Create("video.mkv");
        var             bytes = h.Task.TorrentFile;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                                                                    h.Service.InitializeAsync(h.Task.Id,
                                                                        new CancellationToken(true)));
        var restored = await h.Load();
        Assert.Equal(bytes, restored.TorrentFile);
        Assert.Empty(restored.Files);
        h.AssertNoRemoteWrites();
    }

    [Fact]
    public async Task Initialize_ExportCannotMaskPersistedIdentityMismatch()
    {
        await using var h = await Harness.Create("video.mkv");
        await h.Service.InitializeAsync(h.Task.Id);
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var file = await db.DownloadTaskFiles.SingleAsync();
            file.OriginalRelativePath = "Original/missing.mkv";
            await db.SaveChangesAsync();
        }

        var bytes = h.Task.TorrentFile;
        await h.Update(task => task.TorrentFile = []);
        h.Store.ExportedTorrents[h.Task.InfoHash] = bytes;

        await Assert.ThrowsAsync<DownloadFileIdentityException>(() => h.Service.InitializeAsync(h.Task.Id));
        var restored = await h.Load();
        Assert.Equal("Original/missing.mkv", restored.Files.Single().OriginalRelativePath);
        Assert.Equal(1024, restored.Files.Single().Size);
        Assert.Empty(restored.TorrentFile);
        Assert.Single(h.Store.ExportCalls);
        h.AssertNoRemoteWrites();
    }

    [Fact]
    public async Task Initialize_IdentityMismatchWithValidMetadataDoesNotExport()
    {
        await using var h = await Harness.Create("video.mkv");
        await h.Service.InitializeAsync(h.Task.Id);
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var file = await db.DownloadTaskFiles.SingleAsync();
            file.Size = 1025;
            await db.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<DownloadFileIdentityException>(() => h.Service.InitializeAsync(h.Task.Id));
        Assert.Empty(h.Store.ExportCalls);
        Assert.Equal(1025, (await h.Load()).Files.Single().Size);
        h.AssertNoRemoteWrites();
    }

    [Theory]
    [InlineData("extra")]
    [InlineData("missing")]
    [InlineData("wrong-size")]
    [InlineData("duplicate-path")]
    public async Task Initialize_MissingMetadataRemoteManifestAnomaliesRejectWithoutPersisting(string invalid)
    {
        await using var h = await Harness.CreateWithFiles(("one.txt", 1024), ("two.txt", 1024));
        await h.Service.InitializeAsync(h.Task.Id);
        var persisted = (await h.Load()).Files.OrderBy(file => file.FileIndex)
                                        .Select(file => (file.FileIndex, file.OriginalRelativePath,
                                                         file.CurrentRelativePath,
                                                         file.Size))
                                        .ToList();
        var bytes = h.Task.TorrentFile;
        await h.Update(task => task.TorrentFile = []);
        h.Store.ExportedTorrents[h.Task.InfoHash] = bytes;
        switch (invalid)
        {
            case "extra" :
                h.Store.FileIdentities[h.Task.InfoHash].Add(new TorrentFileSnapshot(90, ".pad/123", 123));
                break;
            case "missing" :
                h.Store.FileIdentities[h.Task.InfoHash].RemoveAt(1);
                break;
            case "wrong-size" :
                h.Store.FileIdentities[h.Task.InfoHash][0] =
                    h.Store.FileIdentities[h.Task.InfoHash][0] with { Size = 999 };
                break;
            case "duplicate-path" :
                h.Store.FileIdentities[h.Task.InfoHash] =
                [
                    new TorrentFileSnapshot(0, "Original\\one.txt", 1024),
                    new TorrentFileSnapshot(1, "Original/one.txt", 1024)
                ];
                break;
        }

        // 导出成功但下游身份核验仍拒绝：零落库（元数据与文件行都保持原样）、零远端写。
        await Assert.ThrowsAsync<DownloadFileIdentityException>(() => h.Service.InitializeAsync(h.Task.Id));
        Assert.Single(h.Store.ExportCalls);
        var restored = await h.Load();
        Assert.Empty(restored.TorrentFile);
        Assert.Equal(persisted,
                     restored.Files.OrderBy(file => file.FileIndex)
                             .Select(file => (file.FileIndex, file.OriginalRelativePath, file.CurrentRelativePath,
                                              file.Size))
                             .ToList());
        h.AssertNoRemoteWrites();
    }

    [Fact]
    public async Task Initialize_MissingMetadataIncompleteJournalRejectsWithoutPersisting()
    {
        await using var h = await Harness.CreateWithFiles(("one.txt", 1024), ("two.txt", 1024));
        await h.Service.InitializeAsync(h.Task.Id);
        var bytes = h.Task.TorrentFile;
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var task = await db.DownloadTasks.Include(task => task.Files).SingleAsync();
            task.PendingSavePath = h.Task.SavePath;
            foreach (var file in task.Files)
            {
                file.PendingRenameFrom = file.CurrentRelativePath;
                file.PendingRenameTo   = "Archived/" + file.FileIndex + ".txt";
            }

            await db.SaveChangesAsync();
        }

        await h.Update(task => task.TorrentFile = []);
        h.Store.ExportedTorrents[h.Task.InfoHash] = bytes;
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var task = await db.DownloadTasks.Include(task => task.Files).SingleAsync();
            task.Files.Single(file => file.FileIndex == 0).PendingRenameTo = null;
            await db.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<DownloadFileIdentityException>(() => h.Service.InitializeAsync(h.Task.Id));
        Assert.Single(h.Store.ExportCalls);
        var restored = await h.Load();
        Assert.Empty(restored.TorrentFile);
        var incomplete = restored.Files.Single(file => file.FileIndex == 0);
        Assert.Equal("Original/one.txt", incomplete.PendingRenameFrom);
        Assert.Null(incomplete.PendingRenameTo);
        Assert.NotNull(restored.Files.Single(item => item.FileIndex == 1).PendingRenameTo);
        h.AssertNoRemoteWrites();
    }

    [Fact]
    public async Task Initialize_MissingMetadataJournalRemoteMismatchRejectsWithoutPersisting()
    {
        await using var h = await Harness.CreateWithFiles(("one.txt", 1024), ("two.txt", 1024));
        await h.Service.InitializeAsync(h.Task.Id);
        var bytes = h.Task.TorrentFile;
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var task = await db.DownloadTasks.Include(task => task.Files).SingleAsync();
            task.PendingSavePath = h.Task.SavePath;
            foreach (var file in task.Files)
            {
                file.PendingRenameFrom = file.CurrentRelativePath;
                file.PendingRenameTo   = "Archived/" + file.FileIndex + ".txt";
            }

            await db.SaveChangesAsync();
        }

        await h.Update(task => task.TorrentFile = []);
        h.Store.ExportedTorrents[h.Task.InfoHash] = bytes;
        h.Store.FileIdentities[h.Task.InfoHash][0] =
            h.Store.FileIdentities[h.Task.InfoHash][0] with { Path = "external.txt" };

        await Assert.ThrowsAsync<DownloadFileIdentityException>(() => h.Service.InitializeAsync(h.Task.Id));
        Assert.Single(h.Store.ExportCalls);
        var restored = await h.Load();
        Assert.Empty(restored.TorrentFile);
        Assert.All(restored.Files, file =>
        {
            Assert.NotNull(file.PendingRenameFrom);
            Assert.NotNull(file.PendingRenameTo);
        });
        h.AssertNoRemoteWrites();
    }

    [Fact]
    public async Task Archive_CleanRootIsBaseMedia_SkipsLocationMove()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        await h.CompleteTestContentAsync();
        Assert.True(await h.Service.ArchiveCompletedAsync(h.Task.Id));
        var task = await h.Load();
        Assert.Equal("/downloads/Media/Anime", task.SavePath);
        Assert.Equal("E01.mkv", task.Files.Single().CurrentRelativePath);
        Assert.Empty(h.Store.SetLocationCalls);
    }

    [Fact]
    public async Task Archive_MixedFiles_SeedUsesFullOriginalRelativePath()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv", "Extras/notes.txt");
        await h.CompleteTestContentAsync();
        Assert.True(await h.Service.ArchiveCompletedAsync(h.Task.Id));
        var task = await h.Load();
        Assert.Equal("/downloads", task.SavePath);
        Assert.Equal("Media/Anime/E01.mkv", task.Files.Single(file => file.FileIndex == 0).CurrentRelativePath);
        Assert.Equal("Seed/Original/Extras/notes.txt",
                     task.Files.Single(file => file.FileIndex == 1).CurrentRelativePath);
        Assert.DoesNotContain(h.Store.RenameFileCalls, call => call.NewPath.Contains(".."));
    }

    [Fact]
    public async Task Preview_DoesNotPersistOverrideOrPerformRemoteOperations()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        await h.Service.InitializeAsync(h.Task.Id);
        var preview =
            await h.Service.PreviewAsync(h.Task.Id, 0,
                                         new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 2.5m));
        Assert.Equal("/downloads/Media/Anime/E02.5.mkv", preview.TargetPath);
        Assert.Equal("/downloads/Media/Anime/Original/【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv", preview.CurrentPath);
        Assert.Null((await h.Load()).Files.Single().EpisodeNumberOverride);
        Assert.Empty(h.Store.RenameFileCalls);
        Assert.Empty(h.Store.SetLocationCalls);
    }

    [Fact]
    public async Task AnimeUiKind_ForSubtitlePreservesCompoundLanguageSuffix()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].chi.jp.ass");
        var view = await h.Service.ApplyAsync(h.Task.Id, 0,
                                              new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 3));
        Assert.Equal(DownloadFileKind.Subtitle, view.Files.Single().Kind);
        Assert.Equal("E03.chi.jp.ass", view.Files.Single().CurrentPath);
    }

    [Fact]
    public async Task Reidentify_ExplicitKindEpisodeRangeAndPathStillWin()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        await h.Service.ApplyAsync(h.Task.Id, 0, new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 90));
        var view = await h.Service.ApplyAsync(h.Task.Id, 0,
                                              new DownloadFileEditRequest(DownloadFileKind.Anime, true, 2.5m, 3.5m,
                                                                          "Manual/custom.mkv"));
        var file = view.Files.Single();
        Assert.Equal("Manual/custom.mkv", file.CurrentPath);
        Assert.Equal(2.5m, file.Episode);
        Assert.Equal(3.5m, file.EpisodeEnd);
        Assert.True((await h.Load()).Files.Single().IsManualOverride);
        await h.Service.ApplyAsync(h.Task.Id, 0, new DownloadFileEditRequest(DownloadFileKind.Seed, true));
        Assert.Equal("Seed/Original/【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv",
                     (await h.Load()).Files.Single().CurrentRelativePath);
    }

    [Fact]
    public async Task Reidentify_ClearsPreviousOverridesAndUsesOriginalName()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        await h.Service.ApplyAsync(h.Task.Id, 0, new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 20));
        var view = await h.Service.ApplyAsync(h.Task.Id, 0, new DownloadFileEditRequest(DownloadFileKind.Anime, true));
        Assert.Equal(1m, view.Files.Single().Episode);
        Assert.Equal("E01.mkv", view.Files.Single().CurrentPath);
        Assert.Null((await h.Load()).Files.Single().EpisodeNumberOverride);
    }

    [Fact]
    public async Task Apply_SeedRequestsWholeTorrentMove_WaitsForObservedLocation()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv",
                                                 "【喵萌奶茶屋】[Test Anime][02][1080p][简日双语].mkv");
        await h.CompleteTestContentAsync();
        await h.Service.ArchiveCompletedAsync(h.Task.Id);
        h.Store.DeferLocation = true;
        var view    = await h.Service.ApplyAsync(h.Task.Id, 0, new DownloadFileEditRequest(DownloadFileKind.Seed));
        var pending = await h.Load();
        Assert.True(view.HasPendingFileOperation);
        Assert.Equal("/downloads/Media/Anime", pending.SavePath);
        Assert.Equal("/downloads", pending.PendingSavePath);
        Assert.Equal("E01.mkv", view.Files[0].CurrentPath);
        Assert.All(pending.Files, file => Assert.NotNull(file.PendingRenameTo));
        Assert.False(await h.Service.ArchiveCompletedAsync(h.Task.Id));
        h.Store.CompleteMoves();
        h.Store.FileIdentities[h.Task.InfoHash] = h.Store.FileIdentities[h.Task.InfoHash]
                                                   .AsEnumerable().Reverse()
                                                   .Select((file, i) => file with { Index = 90 + i }).ToList();
        Assert.True(await h.Service.ArchiveCompletedAsync(h.Task.Id));
        var complete = await h.Load();
        Assert.Null(complete.PendingSavePath);
        Assert.Equal("/downloads", complete.SavePath);
        Assert.Equal("Media/Anime/E02.mkv",
                     complete.Files.Single(file => file.FileIndex == 1).CurrentRelativePath);
        Assert.False((await h.Service.ListAsync(h.Task.Id)).HasPendingFileOperation);
        Assert.Single(h.Store.SetLocationCalls);
    }

    [Fact]
    public async Task CompletedPendingRecovery_DoesNotReplanOrRenameAgain()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        await h.Service.ArchiveCompletedAsync(h.Task.Id);
        h.Store.DeferLocation = true;
        await h.Service.ApplyAsync(h.Task.Id, 0, new DownloadFileEditRequest(DownloadFileKind.Seed));
        await h.Update(task => task.Status = DownloadTaskStatus.Completed);
        h.Store.CompleteMoves();
        var count = h.Store.RenameFileCalls.Count;
        using (await h.Gate.EnterAsync())
        await using (var session = await h.Sessions.CreateAsync())
        {
            Assert.True(await h.Service.RecoverPendingUnderGateAsync(session, h.Task.Id));
        }

        Assert.Equal(count, h.Store.RenameFileCalls.Count);
        Assert.Null((await h.Load()).PendingSavePath);
    }

    [Fact]
    public async Task PendingRecovery_UsesRegisteredTargetsEvenIfFileTemplateChanged()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        await h.Service.ArchiveCompletedAsync(h.Task.Id);
        h.Store.DeferLocation = true;
        await h.Service.ApplyAsync(h.Task.Id, 0, new DownloadFileEditRequest(DownloadFileKind.Seed));
        await h.Update(task => task.Status = DownloadTaskStatus.Completed);
        var pending = await h.Load();
        var loggedTarget = pending.Files.Single().PendingRenameTo;
        Assert.NotNull(loggedTarget);

        // 文件操作登记后修改全局模板：已登记目标必须按日志收尾，不因模板变化被判为“计划已改变”。
        await h.Templates.SaveFileTemplateAsync("changed-{episode}");
        h.Store.CompleteMoves();
        using (await h.Gate.EnterAsync())
        await using (var session = await h.Sessions.CreateAsync())
        {
            Assert.True(await h.Service.RecoverPendingUnderGateAsync(session, h.Task.Id));
        }

        Assert.Equal(loggedTarget, (await h.Load()).Files.Single().CurrentRelativePath);
    }

    [Fact]
    public async Task RemoteSuccessDatabaseFailure_RecoversFromDurableJournalWithoutDuplicateRename()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        await h.Service.InitializeAsync(h.Task.Id);
        h.Store.AfterRenameFile = () => h.FailSave.Enabled = true;
        await Assert.ThrowsAsync<DbUpdateException>(() =>
                                                        h.Service.ApplyAsync(h.Task.Id, 0,
                                                                             new
                                                                                 DownloadFileEditRequest(DownloadFileKind
                                                                                    .Anime, Episode : 4)));
        h.FailSave.Enabled      = false;
        h.Store.AfterRenameFile = null;
        var pending = await h.Load();
        Assert.NotNull(pending.Files.Single().PendingRenameTo);
        Assert.Equal(4m, pending.Files.Single().EpisodeNumberOverride);
        h.Store.FileIdentities[h.Task.InfoHash][0] = h.Store.FileIdentities[h.Task.InfoHash][0] with { Index = 77 };
        await h.Service.InitializeAsync(h.Task.Id);
        using (await h.Gate.EnterAsync())
        await using (var session = await h.Sessions.CreateAsync())
        {
            Assert.True(await h.Service.RecoverPendingUnderGateAsync(session, h.Task.Id));
        }

        Assert.Single(h.Store.RenameFileCalls);
        Assert.Equal("E04.mkv", (await h.Load()).Files.Single().CurrentRelativePath);
    }

    [Fact]
    public async Task Apply_RemoteReindexAfterEveryRenameDoesNotChangeInternalEditKeys()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv",
                                                 "【喵萌奶茶屋】[Test Anime][02][1080p][简日双语].mkv");
        await h.Service.InitializeAsync(h.Task.Id);
        var originals = (await h.Load()).Files.ToDictionary(file => file.FileIndex, file => file.Id);
        var nextIndex = 50;
        h.Store.AfterRenameFile = () =>
            h.Store.FileIdentities[h.Task.InfoHash] = h.Store.FileIdentities[h.Task.InfoHash]
                                                       .AsEnumerable().Reverse()
                                                       .Select(file => file with { Index = nextIndex++ }).ToList();
        await h.Service.ApplyAsync(h.Task.Id, 0, new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 3));
        var view = await h.Service.ApplyAsync(h.Task.Id, 1,
                                              new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 4));
        Assert.Equal("E03.mkv", view.Files.Single(file => file.Index == 0).CurrentPath);
        Assert.Equal("E04.mkv", view.Files.Single(file => file.Index == 1).CurrentPath);
        Assert.All((await h.Load()).Files, file => Assert.Equal(originals[file.FileIndex], file.Id));
        Assert.All(h.Store.FileIdentities[h.Task.InfoHash], file => Assert.True(file.Index >= 50));
        Assert.Empty(h.Store.SetLocationCalls);
    }

    [Fact]
    public async Task PendingRecovery_PartiallyRenamedEqualSizeFilesMatchFromOrToAfterReindex()
    {
        const string    first  = "【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv";
        const string    second = "【喵萌奶茶屋】[Test Anime][02][1080p][简日双语].mkv";
        await using var h      = await Harness.CreateWithFiles((first, 1024), (second, 1024));
        await h.Service.InitializeAsync(h.Task.Id);
        h.Store.AfterRenameFile = () => throw new IOException("Injected lost rename response");
        await Assert.ThrowsAsync<IOException>(() => h.Service.ApplyAsync(h.Task.Id, 0,
                                                                         new DownloadFileEditRequest(DownloadFileKind
                                                                            .Anime, Episode : 3)));
        h.Store.AfterRenameFile = null;
        var pending = await h.Load();
        Assert.All(pending.Files, file => Assert.NotNull(file.PendingRenameTo));
        Assert.Contains(h.Store.FileIdentities[h.Task.InfoHash], file => file.Path == "E03.mkv");
        Assert.Contains(h.Store.FileIdentities[h.Task.InfoHash], file => file.Path == "Original/" + second);
        h.Store.FileIdentities[h.Task.InfoHash] = h.Store.FileIdentities[h.Task.InfoHash]
                                                   .AsEnumerable().Reverse()
                                                   .Select((file, i) => file with { Index = 80 + i }).ToList();
        // Initialize must also accept a half-executed durable journal, without comparing metadata and qB indices.
        await h.Service.InitializeAsync(h.Task.Id);
        using (await h.Gate.EnterAsync())
        await using (var session = await h.Sessions.CreateAsync())
        {
            Assert.True(await h.Service.RecoverPendingUnderGateAsync(session, h.Task.Id));
        }

        Assert.Equal(2, h.Store.RenameFileCalls.Count);
        Assert.Single(h.Store.RenameFileCalls, call => call.NewPath == "E03.mkv");
        Assert.Single(h.Store.RenameFileCalls, call => call.NewPath == "E02.mkv");
        Assert.All((await h.Load()).Files, file =>
        {
            Assert.Null(file.PendingRenameFrom);
            Assert.Null(file.PendingRenameTo);
        });
    }

    [Theory]
    [InlineData("third-path")]
    [InlineData("wrong-size")]
    [InlineData("extra")]
    [InlineData("missing")]
    [InlineData("duplicate-path")]
    [InlineData("both-from-and-to")]
    [InlineData("reused-file")]
    public async Task PendingRecovery_UnmatchedOrAmbiguousFilesRejectBeforeAnySideEffect(string invalid)
    {
        await using var h = await Harness.CreateWithFiles(("one.txt", 1024), ("two.txt", 1024));
        await h.Service.InitializeAsync(h.Task.Id);
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var task = await db.DownloadTasks.Include(task => task.Files).SingleAsync();
            task.PendingSavePath = "/downloads";
            foreach (var file in task.Files)
            {
                file.PendingRenameFrom = file.CurrentRelativePath;
                file.PendingRenameTo   = "Archived/" + file.FileIndex + ".txt";
            }

            if (invalid == "reused-file")
                task.Files.Single(file => file.FileIndex == 1).PendingRenameFrom = "Original/one.txt";
            await db.SaveChangesAsync();
        }

        h.Store.FileIdentities[h.Task.InfoHash] =
        [
            new TorrentFileSnapshot(71, "Original/one.txt", 1024),
            new TorrentFileSnapshot(99, "Original/two.txt", 1024)
        ];
        var files = h.Store.FileIdentities[h.Task.InfoHash];
        switch (invalid)
        {
            case "third-path" :
                files[1] = files[1] with { Path = "external.txt" };
                break;
            case "wrong-size" :
                files[1] = files[1] with { Size = 999 };
                break;
            case "extra" :
                files.Add(new TorrentFileSnapshot(100, ".pad/123", 123));
                break;
            case "missing" :
                files.RemoveAt(1);
                break;
            case "duplicate-path" :
                files[1] = files[1] with { Path = "Original\\one.txt" };
                break;
            case "both-from-and-to" :
                files[1] = files[1] with { Path = "Archived/0.txt" };
                break;
        }

        using (await h.Gate.EnterAsync())
        await using (var session = await h.Sessions.CreateAsync())
        {
            await Assert.ThrowsAsync<DownloadFileIdentityException>(() =>
                                                                        h.Service.RecoverPendingUnderGateAsync(session,
                                                                            h.Task.Id));
        }

        Assert.Empty(h.Store.RenameFileCalls);
        Assert.Empty(h.Store.SetLocationCalls);
        var pending = await h.Load();
        Assert.NotNull(pending.PendingSavePath);
        Assert.All(pending.Files, file => Assert.NotNull(file.PendingRenameTo));
    }

    [Fact]
    public async Task PendingRecovery_RechecksNewUnmanagedOccupancyBeforeMoving()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        await h.Service.ArchiveCompletedAsync(h.Task.Id);
        h.Store.DeferLocation = true;
        await h.Service.ApplyAsync(h.Task.Id, 0, new DownloadFileEditRequest(DownloadFileKind.Seed));
        var pending     = await h.Load();
        var destination = pending.Files.Single().PendingRenameTo!;
        h.Store.Torrents[h.Task.InfoHash] = h.Store.Torrents[h.Task.InfoHash] with { IsMoving = false };
        var hash = new string('b', 40);
        h.Store.AddTorrent(hash, "external", QbittorrentTorrentCategory.Seeding, 1, "/downloads",
                           [destination], ["unmanaged"]);
        // 大小与任务文件不同：不是同一资源的交叉做种，而是真实覆盖，必须拦截。
        h.Store.FileIdentities[hash] = [new TorrentFileSnapshot(0, destination, 4096)];
        var renameCount = h.Store.RenameFileCalls.Count;
        var moveCount   = h.Store.SetLocationCalls.Count;
        using (await h.Gate.EnterAsync())
        await using (var session = await h.Sessions.CreateAsync())
        {
            await Assert.ThrowsAsync<TargetPathOccupiedException>(() =>
                                                                      h.Service.RecoverPendingUnderGateAsync(session,
                                                                          h.Task.Id));
        }

        Assert.Equal(renameCount, h.Store.RenameFileCalls.Count);
        Assert.Equal(moveCount, h.Store.SetLocationCalls.Count);
        Assert.NotNull((await h.Load()).PendingSavePath);
    }

    [Fact]
    public async Task PendingRecovery_RechecksDatabasePendingDestinationAfterRemoteSuccess()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        await h.Service.InitializeAsync(h.Task.Id);
        h.Store.AfterRenameFile = () => h.FailSave.Enabled = true;
        await Assert.ThrowsAsync<DbUpdateException>(() =>
                                                        h.Service.ApplyAsync(h.Task.Id, 0,
                                                                             new
                                                                                 DownloadFileEditRequest(DownloadFileKind
                                                                                    .Anime, Episode : 4)));
        h.FailSave.Enabled      = false;
        h.Store.AfterRenameFile = null;
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var other = new DownloadTask
            {
                Id              = Guid.NewGuid(), InfoHash         = new string('b', 40), SavePath = "/other",
                PendingSavePath = "/downloads/Media/Anime", Status = DownloadTaskStatus.Completed
            };
            other.Files.Add(new DownloadTaskFile
            {
                Id                   = Guid.NewGuid(), DownloadTaskId   = other.Id, FileIndex = 0,
                OriginalRelativePath = "other.mkv", CurrentRelativePath = "other.mkv",
                PendingRenameFrom    = "other.mkv", PendingRenameTo     = "E04.mkv"
            });
            db.Add(other);
            await db.SaveChangesAsync();
        }

        var renameCount = h.Store.RenameFileCalls.Count;
        using (await h.Gate.EnterAsync())
        await using (var session = await h.Sessions.CreateAsync())
        {
            await Assert.ThrowsAsync<TargetPathOccupiedException>(() =>
                                                                      h.Service.RecoverPendingUnderGateAsync(session,
                                                                          h.Task.Id));
        }

        Assert.Equal(renameCount, h.Store.RenameFileCalls.Count);
        Assert.Empty(h.Store.SetLocationCalls);
        Assert.NotNull((await h.Load()).Files.Single().PendingRenameTo);
    }

    [Fact]
    public async Task PendingRecovery_MetadataRecoveryKeepsJournalUntilExistingRecoveryRules()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        await h.Service.InitializeAsync(h.Task.Id);
        h.Store.AfterRenameFile = () => h.FailSave.Enabled = true;
        await Assert.ThrowsAsync<DbUpdateException>(() =>
                                                        h.Service.ApplyAsync(h.Task.Id, 0,
                                                                             new
                                                                                 DownloadFileEditRequest(DownloadFileKind
                                                                                    .Anime, Episode : 4)));
        h.FailSave.Enabled      = false;
        h.Store.AfterRenameFile = null;
        var pending = await h.Load();
        Assert.NotNull(pending.Files.Single().PendingRenameTo);
        var bytes = h.Task.TorrentFile;
        await h.Update(task => task.TorrentFile = []);
        h.Store.ExportedTorrents[h.Task.InfoHash] = bytes;

        await h.Service.InitializeAsync(h.Task.Id);
        var recovered = await h.Load();
        Assert.Equal(bytes, recovered.TorrentFile);
        Assert.Equal("E04.mkv", recovered.Files.Single().PendingRenameTo);
        Assert.Equal("Original/【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv",
                     recovered.Files.Single().PendingRenameFrom);
        Assert.Equal(4m, recovered.Files.Single().EpisodeNumberOverride);
        Assert.Single(h.Store.ExportCalls);
        using (await h.Gate.EnterAsync())
        await using (var session = await h.Sessions.CreateAsync())
        {
            Assert.True(await h.Service.RecoverPendingUnderGateAsync(session, h.Task.Id));
        }

        Assert.Single(h.Store.RenameFileCalls);
        Assert.Equal("E04.mkv", (await h.Load()).Files.Single().CurrentRelativePath);
        Assert.Single(h.Store.ExportCalls);
    }

    [Fact]
    public async Task LastSeedChangedToAnime_MovesMixedRootBackToClean()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        await h.Service.ApplyAsync(h.Task.Id, 0, new DownloadFileEditRequest(DownloadFileKind.Seed));
        await h.Service.ApplyAsync(h.Task.Id, 0, new DownloadFileEditRequest(DownloadFileKind.Anime));
        Assert.Equal("/downloads/Media/Anime", (await h.Load()).SavePath);
        Assert.Equal("E01.mkv", (await h.Load()).Files.Single().CurrentRelativePath);
        Assert.Equal(2, h.Store.SetLocationCalls.Count);
    }

    [Fact]
    public async Task Apply_AddSeedToCompletedCleanTask_MovesWholeTorrentToGlobalRoot()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv",
                                                 "【喵萌奶茶屋】[Test Anime][02][1080p][简日双语].mkv");
        await h.CompleteTestContentAsync();
        Assert.True(await h.Service.ArchiveCompletedAsync(h.Task.Id));
        // 文件服务只负责布局；数据库完成状态由对账服务推进，这里显式补齐以覆盖人工切根的前置条件。
        await h.Update(task => task.Status = DownloadTaskStatus.Completed);
        Assert.Equal(DownloadTaskStatus.Completed, (await h.Load()).Status);
        string retainedAbsolute;
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var retained = await db.DownloadTaskFiles.AsNoTracking()
                                   .SingleAsync(file => file.DownloadTaskId == h.Task.Id && file.FileIndex == 1);
            retainedAbsolute = "/downloads/Media/Anime/" + retained.CurrentRelativePath;
        }

        await h.Service.ApplyAsync(h.Task.Id, 0, new DownloadFileEditRequest(DownloadFileKind.Seed));

        var task = await h.Load();
        Assert.Equal("/downloads", task.SavePath);
        Assert.Equal("/downloads", h.Store.Torrents[h.Task.InfoHash].SavePath);
        Assert.Equal("Seed/Original/【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv",
                     task.Files.Single(file => file.FileIndex == 0).CurrentRelativePath);
        var retainedFile = task.Files.Single(file => file.FileIndex == 1);
        Assert.Equal("Media/Anime/E02.mkv", retainedFile.CurrentRelativePath);
        Assert.Equal(retainedAbsolute, "/downloads/" + retainedFile.CurrentRelativePath);
        Assert.Equal(retainedAbsolute,
                     "/downloads/" + h.Store.FileIdentities[h.Task.InfoHash].Single(file => file.Index == 1).Path);
    }

    [Fact]
    public async Task Apply_RemoveLastSeedFromCompletedMixedTask_MovesBackToMediaRoot()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv",
                                                 "Extras/notes.txt");
        await h.CompleteTestContentAsync();
        Assert.True(await h.Service.ArchiveCompletedAsync(h.Task.Id));
        // 文件服务只负责布局；数据库完成状态由对账服务推进，这里显式补齐以覆盖人工切根的前置条件。
        await h.Update(task => task.Status = DownloadTaskStatus.Completed);
        Assert.Equal(DownloadTaskStatus.Completed, (await h.Load()).Status);
        string retainedAbsolute;
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var retained = await db.DownloadTaskFiles.AsNoTracking()
                                   .SingleAsync(file => file.DownloadTaskId == h.Task.Id && file.FileIndex == 0);
            Assert.Equal("Media/Anime/E01.mkv", retained.CurrentRelativePath);
            retainedAbsolute = "/downloads/" + retained.CurrentRelativePath;
        }

        await h.Service.ApplyAsync(h.Task.Id, 1,
                                   new DownloadFileEditRequest(DownloadFileKind.Anime, AnimeRelativePath : "E02.mkv"));

        var task = await h.Load();
        Assert.Equal("/downloads/Media/Anime", task.SavePath);
        Assert.Equal("/downloads/Media/Anime", h.Store.Torrents[h.Task.InfoHash].SavePath);
        var retainedFile = task.Files.Single(file => file.FileIndex == 0);
        Assert.Equal("E01.mkv", retainedFile.CurrentRelativePath);
        Assert.Equal(retainedAbsolute, "/downloads/Media/Anime/" + retainedFile.CurrentRelativePath);
        Assert.Equal(retainedAbsolute,
                     "/downloads/Media/Anime/" +
                     h.Store.FileIdentities[h.Task.InfoHash].Single(file => file.Index == 0).Path);
        Assert.Equal("E02.mkv", task.Files.Single(file => file.FileIndex == 1).CurrentRelativePath);
        Assert.Equal("E02.mkv", h.Store.FileIdentities[h.Task.InfoHash].Single(file => file.Index == 1).Path);
    }

    [Fact]
    public async Task Apply_ChangeOneSeedWhileAnotherRemains_KeepsGlobalRoot()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv",
                                                 "Extras/notes.txt", "Extras/readme.txt");
        await h.CompleteTestContentAsync();
        Assert.True(await h.Service.ArchiveCompletedAsync(h.Task.Id));
        // 文件服务只负责布局；数据库完成状态由对账服务推进，这里显式补齐以覆盖人工切根的前置条件。
        await h.Update(task => task.Status = DownloadTaskStatus.Completed);
        Assert.Equal(DownloadTaskStatus.Completed, (await h.Load()).Status);
        Assert.Equal("/downloads", (await h.Load()).SavePath);

        await h.Service.ApplyAsync(h.Task.Id, 1,
                                   new DownloadFileEditRequest(DownloadFileKind.Anime, AnimeRelativePath : "E02.mkv"));

        var task = await h.Load();
        Assert.Equal("/downloads", task.SavePath);
        Assert.Equal("Media/Anime/E02.mkv", task.Files.Single(file => file.FileIndex == 1).CurrentRelativePath);
        var remainingSeed = task.Files.Single(file => file.FileIndex                 == 2);
        Assert.Equal(DownloadFileKind.Seed, remainingSeed.Kind);
        Assert.Equal("Seed/Original/Extras/readme.txt", remainingSeed.CurrentRelativePath);
    }

    [Fact]
    public async Task PreviewAndApply_UnselectedAnimeToSeedInMixedPackage_KeepRoot()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv",
                                                 "【喵萌奶茶屋】[Test Anime][02][1080p][简日双语].mkv",
                                                 "Extras/notes.txt");
        await h.CompleteTestContentAsync();
        Assert.True(await h.Service.ArchiveCompletedAsync(h.Task.Id));
        await h.Update(task => task.Status = DownloadTaskStatus.Completed);
        // 被编辑的正片本身未选中：明确编辑的文件不受“未选中文件保留绝对路径”限制。
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var file = await db.DownloadTaskFiles.SingleAsync(value => value.DownloadTaskId == h.Task.Id &&
                                                                       value.FileIndex      == 1);
            file.IsSelectedForDownload = false;
            await db.SaveChangesAsync();
        }

        var request        = new DownloadFileEditRequest(DownloadFileKind.Seed);
        var renameBefore   = h.Store.RenameFileCalls.Count;
        var locationBefore = h.Store.SetLocationCalls.Count;
        var preview        = await h.Service.PreviewAsync(h.Task.Id, 1, request);
        Assert.Equal("/downloads", preview.CurrentRootPath);
        Assert.Equal("/downloads", preview.TargetRootPath);
        Assert.False(preview.RequiresRootRename);
        Assert.Equal("/downloads/Seed/Original/【喵萌奶茶屋】[Test Anime][02][1080p][简日双语].mkv",
                     preview.TargetPath);
        Assert.Equal(renameBefore, h.Store.RenameFileCalls.Count);
        Assert.Equal(locationBefore, h.Store.SetLocationCalls.Count);

        var view = await h.Service.ApplyAsync(h.Task.Id, 1, request);
        Assert.Equal("/downloads", (await h.Load()).SavePath);
        Assert.Equal(DownloadFileKind.Seed, view.Files.Single(file => file.Index == 1).Kind);
        Assert.Equal("Seed/Original/【喵萌奶茶屋】[Test Anime][02][1080p][简日双语].mkv",
                     view.Files.Single(file => file.Index == 1).CurrentPath);
        Assert.Equal("Media/Anime/E01.mkv", view.Files.Single(file => file.Index            == 0).CurrentPath);
        Assert.Equal("Seed/Original/Extras/notes.txt", view.Files.Single(file => file.Index == 2).CurrentPath);
        Assert.Equal("/downloads", h.Store.Torrents[h.Task.InfoHash].SavePath);
    }

    [Fact]
    public async Task PreviewAndApply_RootChangeWouldMoveRetainedFile_BothRejectWithoutRemoteWrites()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv",
                                                 "Extras/notes.txt");
        await h.CompleteTestContentAsync();
        Assert.Equal("/downloads/Media/Anime", (await h.Load()).SavePath);
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var notes = await db.DownloadTaskFiles.SingleAsync(value => value.DownloadTaskId == h.Task.Id &&
                                                                        value.FileIndex      == 1);
            notes.IsSelectedForDownload = false;
            // 未选中做种文件停在媒体根下的自定义目录；把正片改成种子会让整包从媒体根切回 /downloads，
            // 同时按标准种子目录重算这份保留文件，预览与保存都必须拒绝。
            notes.CurrentRelativePath   = "Parked/notes.txt";
            await db.SaveChangesAsync();
        }

        h.Store.FileIdentities[h.Task.InfoHash] =
            h.Store.FileIdentities[h.Task.InfoHash]
             .Select(file => file.Index == 1 ? file with { Path = "Parked/notes.txt" } : file).ToList();

        var renameBefore   = h.Store.RenameFileCalls.Count;
        var locationBefore = h.Store.SetLocationCalls.Count;
        var request        = new DownloadFileEditRequest(DownloadFileKind.Seed);
        await Assert.ThrowsAsync<TargetPathOccupiedException>(() =>
                                                                  h.Service.PreviewAsync(h.Task.Id, 0, request));
        await Assert.ThrowsAsync<TargetPathOccupiedException>(() =>
                                                                  h.Service.ApplyAsync(h.Task.Id, 0, request));

        Assert.Equal(renameBefore, h.Store.RenameFileCalls.Count);
        Assert.Equal(locationBefore, h.Store.SetLocationCalls.Count);
        var task = await h.Load();
        Assert.Equal("/downloads/Media/Anime", task.SavePath);
        Assert.Null(task.PendingSavePath);
        Assert.All(task.Files, file => Assert.Null(file.PendingRenameTo));
    }

    [Fact]
    public async Task PreviewAndApply_SameRootEdit_KeepsLegacyRelayoutRulesForRetainedFile()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv",
                                                 "Extras/notes.txt");
        await h.CompleteTestContentAsync();
        Assert.True(await h.Service.ArchiveCompletedAsync(h.Task.Id));
        Assert.Equal("/downloads", (await h.Load()).SavePath);
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var notes = await db.DownloadTaskFiles.SingleAsync(value => value.DownloadTaskId == h.Task.Id &&
                                                                        value.FileIndex      == 1);
            notes.IsSelectedForDownload = false;
            notes.CurrentRelativePath   = "Parked/notes.txt";
            await db.SaveChangesAsync();
        }

        h.Store.FileIdentities[h.Task.InfoHash] =
            h.Store.FileIdentities[h.Task.InfoHash]
             .Select(file => file.Index == 1 ? file with { Path = "Parked/notes.txt" } : file).ToList();

        var locationBefore = h.Store.SetLocationCalls.Count;
        var request        = new DownloadFileEditRequest(DownloadFileKind.Seed);
        var preview        = await h.Service.PreviewAsync(h.Task.Id, 0, request);
        Assert.Equal("/downloads", preview.CurrentRootPath);
        Assert.Equal("/downloads", preview.TargetRootPath);
        Assert.False(preview.RequiresRootRename);
        Assert.Equal("/downloads/Seed/Original/【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv",
                     preview.TargetPath);

        var view = await h.Service.ApplyAsync(h.Task.Id, 0, request);
        Assert.Equal("/downloads", (await h.Load()).SavePath);
        Assert.Equal(locationBefore, h.Store.SetLocationCalls.Count);
        Assert.Equal("Seed/Original/Extras/notes.txt", view.Files.Single(file => file.Index == 1).CurrentPath);
        Assert.Equal("Seed/Original/【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv",
                     view.Files.Single(file => file.Index == 0).CurrentPath);
    }

    [Theory]
    [InlineData("../escape.mkv")]
    [InlineData("/absolute.mkv")]
    [InlineData("C:/escape.mkv")]
    [InlineData("Anime//file.mkv")]
    public async Task ManualPathRejectsTraversalAndAbsolutePaths(string path)
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        await Assert.ThrowsAsync<ArgumentException>(() => h.Service.ApplyAsync(h.Task.Id, 0,
                                                                               new
                                                                                   DownloadFileEditRequest(DownloadFileKind
                                                                                          .Anime,
                                                                                       AnimeRelativePath : path)));
        Assert.Empty(h.Store.RenameFileCalls);
    }

    [Fact]
    public async Task SameTorrentTargetCollisionRejectedBeforeRemoteOperations()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv",
                                                 "【喵萌奶茶屋】[Test Anime][02][1080p][简日双语].mkv");
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Service.ApplyAsync(h.Task.Id, 1,
                                                                new DownloadFileEditRequest(DownloadFileKind.Anime,
                                                                    Episode : 1)));
        Assert.Empty(h.Store.RenameFileCalls);
    }

    [Fact]
    public async Task OtherDatabaseTaskOccupiedFileBlocksPlan()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var other = new DownloadTask
            {
                Id     = Guid.NewGuid(), InfoHash = new string('a', 40), SavePath = "/downloads/Media/Anime",
                Status = DownloadTaskStatus.Completed
            };
            other.Files.Add(new DownloadTaskFile
            {
                Id                   = Guid.NewGuid(), DownloadTaskId = other.Id, FileIndex = 0,
                OriginalRelativePath = "x.mkv", CurrentRelativePath   = "E01.mkv"
            });
            db.Add(other);
            await db.SaveChangesAsync();
        }

        // 归档证据矩阵：占用不再以异常呈现——保留原位并记录待核对，绝不移动。
        Assert.True(await h.Service.ArchiveCompletedAsync(h.Task.Id));
        Assert.Empty(h.Store.RenameFileCalls);
        var review = DownloadArchiveReview.FromJson((await h.Load()).ArchiveReview);
        Assert.NotNull(review);
        Assert.NotEmpty(review.Reason);
        Assert.Contains("占用", review.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReplacedCompletedTaskWithoutQbTorrent_AutoReleasesAndArchives()
    {
        await using var h           = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        var             incumbentId = Guid.NewGuid();
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            db.Add(new MediaSubject { Id = 123, Name = "Test Anime", NameCn = "Test Anime", Platform = "TV" });
            await db.SaveChangesAsync();
        }

        // 先物化文件计划：登记表的待完成优胜需要指向本任务的正片文件。
        await h.Service.InitializeAsync(h.Task.Id);
        await h.Update(task =>
        {
            task.SubjectId = 123;
            task.Version   = 2;
        });
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var incumbentFileId = Guid.NewGuid();
            var incumbent = new DownloadTask
            {
                Id        = incumbentId, InfoHash = new string('a', 40), SavePath = "/downloads/Media/Anime",
                SubjectId = 123, Episode          = 1, Version = 1, Status = DownloadTaskStatus.Completed
            };
            incumbent.Files.Add(new DownloadTaskFile
            {
                Id                   = incumbentFileId, DownloadTaskId = incumbent.Id, FileIndex = 0,
                OriginalRelativePath = "old.mkv", CurrentRelativePath  = "E01.mkv", Size         = 1024
            });
            db.Add(incumbent);
            // 逐集承接关系以登记表为准：本任务是待完成优胜，旧现任的正片是承接对象。
            var myFileId = await db.DownloadTaskFiles.AsNoTracking()
                                   .Where(file => file.DownloadTaskId == h.Task.Id)
                                   .Select(file => file.Id).SingleAsync();
            db.EpisodeVersions.Add(new EpisodeVersion
            {
                SubjectId = 123, Episode = 1, IncumbentVideoFileId = incumbentFileId, PendingVideoFileId = myFileId
            });
            await db.SaveChangesAsync();
        }

        // 现任种子已缺种且无其他任务/外部种子交叉引用：自动放行覆盖归档并解除旧主路径占位。
        Assert.True(await h.Service.ArchiveCompletedAsync(h.Task.Id));
        var archived = await h.Load();
        Assert.Equal("E01.mkv", archived.Files.Single().CurrentRelativePath);
        Assert.Null(archived.ArchiveReview);

        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var released = await db.DownloadTasks.Include(value => value.Files)
                                   .SingleAsync(value => value.Id == incumbentId);
            var releasedFile = released.Files.Single();
            Assert.StartsWith($".replaced/{incumbentId:N}/{h.Task.Id:N}-0", releasedFile.CurrentRelativePath,
                              StringComparison.OrdinalIgnoreCase);
            Assert.Equal(releasedFile.CurrentRelativePath, releasedFile.PublishedRelativePath);
        }
    }

    [Fact]
    public async Task ReplacedCompletedTaskWithoutQbTorrent_StillBlocksWhenExternalTorrentOccupiesPath()
    {
        await using var h           = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        var             incumbentId = Guid.NewGuid();
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            db.Add(new MediaSubject { Id = 123, Name = "Test Anime", NameCn = "Test Anime", Platform = "TV" });
            await db.SaveChangesAsync();
        }

        await h.Service.InitializeAsync(h.Task.Id);
        await h.Update(task =>
        {
            task.SubjectId = 123;
            task.Version   = 2;
        });
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var incumbentFileId = Guid.NewGuid();
            var incumbent = new DownloadTask
            {
                Id        = incumbentId, InfoHash = new string('a', 40), SavePath = "/downloads/Media/Anime",
                SubjectId = 123, Episode          = 1, Version = 1, Status = DownloadTaskStatus.Completed
            };
            incumbent.Files.Add(new DownloadTaskFile
            {
                Id                   = incumbentFileId, DownloadTaskId = incumbent.Id, FileIndex = 0,
                OriginalRelativePath = "old.mkv", CurrentRelativePath  = "E01.mkv", Size         = 1024
            });
            db.Add(incumbent);
            var myFileId = await db.DownloadTaskFiles.AsNoTracking()
                                   .Where(file => file.DownloadTaskId == h.Task.Id)
                                   .Select(file => file.Id).SingleAsync();
            db.EpisodeVersions.Add(new EpisodeVersion
            {
                SubjectId = 123, Episode = 1, IncumbentVideoFileId = incumbentFileId, PendingVideoFileId = myFileId
            });
            await db.SaveChangesAsync();
        }

        // 外部种子仍占同一路径：即使受管旧主已缺种也必须拦截并保持旧主路径不动。
        var externalHash = new string('b', 40);
        h.Store.AddTorrent(externalHash, "external", QbittorrentTorrentCategory.Seeding, 1, "/downloads/Media/Anime",
                           ["E01.mkv"], ["other"]);
        h.Store.FileIdentities[externalHash] = [new TorrentFileSnapshot(0, "E01.mkv", 2048)];

        Assert.True(await h.Service.ArchiveCompletedAsync(h.Task.Id));
        var held = await h.Load();
        Assert.NotEqual("E01.mkv", held.Files.Single().CurrentRelativePath);
        Assert.Empty(h.Store.RenameFileCalls);
        Assert.NotNull(DownloadArchiveReview.FromJson(held.ArchiveReview));

        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var unchanged = await db.DownloadTasks.Include(value => value.Files)
                                    .SingleAsync(value => value.Id == incumbentId);
            Assert.Equal("E01.mkv", unchanged.Files.Single().CurrentRelativePath);
        }
    }

    [Fact]
    public async Task UnmanagedQbTorrentAllTagsOccupiedFileBlocksPlan()
    {
        await using var h    = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        var             hash = new string('a', 40);
        h.Store.AddTorrent(hash, "unmanaged", QbittorrentTorrentCategory.Seeding, 1, "/downloads/Media/Anime",
                           ["E01.mkv"], ["another-source"]);
        // 大小与任务文件不同：不是同一资源的交叉做种，而是真实覆盖，必须拦截（保留原位并待核对）。
        h.Store.FileIdentities[hash] = [new TorrentFileSnapshot(0, "E01.mkv", 4096)];
        Assert.True(await h.Service.ArchiveCompletedAsync(h.Task.Id));
        Assert.Empty(h.Store.RenameFileCalls);
        var review = DownloadArchiveReview.FromJson((await h.Load()).ArchiveReview);
        Assert.NotNull(review);
        Assert.NotEmpty(review.Reason);
        Assert.Contains("占用", review.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnderGateArchiveDoesNotReenterSharedGate()
    {
        await using var h       = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv");
        using var       lease   = await h.Gate.EnterAsync();
        using var       timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var session = await h.Sessions.CreateAsync();
        Assert.True(await h.Service.ArchiveCompletedUnderGateAsync(session, h.Task.Id,
                                                                   h.Store.Torrents[h.Task.InfoHash], timeout.Token));
    }

    [Fact]
    public async Task DirectorySnapshotsRemainStableAfterSettingsChange()
    {
        await using var h = await Harness.Create("notes.txt");
        await h.Directories.SaveAsync("NewMedia", "NewSeed");
        await h.CompleteTestContentAsync();
        await h.Service.ArchiveCompletedAsync(h.Task.Id);
        Assert.Equal("Seed/Original/notes.txt", (await h.Load()).Files.Single().CurrentRelativePath);
    }

    [Fact]
    public async Task UnparsedSeedViewDoesNotPretendTaskEpisodeWasIdentified()
    {
        await using var h    = await Harness.Create("unidentified.mkv");
        var             view = await h.Service.ListAsync(h.Task.Id);
        Assert.Equal(DownloadFileKind.Seed, view.Files.Single().Kind);
        Assert.Null(view.Files.Single().Episode);
    }

    /// <summary>列表投影逐文件暴露选择、承接与复用结果；承接方命名按集合批量解析，已删除的承接方保持空。</summary>
    [Fact]
    public async Task List_ProjectsFileSelectionSupersessionReuseAndSize()
    {
        await using var h = await Harness.CreateWithFiles(("first.mkv", 1024), ("second.mkv", 2048),
                                                          ("third.mkv", 4096), ("fourth.mkv", 8192),
                                                          ("fifth.mkv", 16384));
        var firstSuccessor   = Guid.NewGuid();
        var secondSuccessor  = Guid.NewGuid();
        var missingSuccessor = Guid.NewGuid();
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            db.AddRange(new DownloadTask
                        {
                            Id             = firstSuccessor, InfoHash = new string('a', 40), SavePath = "/downloads",
                            NamingSnapshot = "第一承接任务"
                        },
                        new DownloadTask
                        {
                            Id             = secondSuccessor, InfoHash = new string('b', 40), SavePath = "/downloads",
                            NamingSnapshot = "第二承接任务"
                        });
            await db.SaveChangesAsync();
        }

        await h.Service.InitializeAsync(h.Task.Id);
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var files = await db.DownloadTaskFiles.OrderBy(file => file.FileIndex).ToListAsync();
            files[0].VerificationOutcome   = DownloadFileVerificationOutcomes.ReusedVerified;
            files[1].VerificationOutcome   = DownloadFileVerificationOutcomes.ReuseUnverified;
            files[2].IsSelectedForDownload = false;
            files[2].SelectionReason       = "同集包内择优落选";
            files[2].SupersededByTaskId    = firstSuccessor;
            files[3].IsSelectedForDownload = false;
            files[3].SelectionReason       = "已被更优任务替代：第二承接任务";
            files[3].SupersededByTaskId    = secondSuccessor;
            files[4].IsSelectedForDownload = false;
            files[4].SelectionReason       = "已被更优任务替代：已删除任务";
            files[4].SupersededByTaskId    = missingSuccessor;
            await db.SaveChangesAsync();
        }

        var view   = await h.Service.ListAsync(h.Task.Id);
        var listed = view.Files.OrderBy(file => file.Index).ToArray();
        Assert.Equal([1024L, 2048L, 4096L, 8192L, 16384L], listed.Select(file => file.Size));
        Assert.True(listed[0].IsSelectedForDownload);
        Assert.Null(listed[0].SelectionReason);
        Assert.Null(listed[0].SupersededByTaskId);
        Assert.Null(listed[0].SupersededByNaming);
        Assert.Equal(DownloadFileVerificationOutcomes.ReusedVerified, listed[0].VerificationOutcome);
        Assert.True(listed[1].IsSelectedForDownload);
        Assert.Equal(DownloadFileVerificationOutcomes.ReuseUnverified, listed[1].VerificationOutcome);
        Assert.False(listed[2].IsSelectedForDownload);
        Assert.Equal("同集包内择优落选", listed[2].SelectionReason);
        Assert.Equal(firstSuccessor, listed[2].SupersededByTaskId);
        Assert.Equal("第一承接任务", listed[2].SupersededByNaming);
        Assert.Equal(secondSuccessor, listed[3].SupersededByTaskId);
        Assert.Equal("第二承接任务", listed[3].SupersededByNaming);
        Assert.Equal(missingSuccessor, listed[4].SupersededByTaskId);
        Assert.Null(listed[4].SupersededByNaming);
    }

    [Fact]
    public async Task UnparsedLegacyFile_ManualEpisodeBuildsFromBoundSubjectAndCurrentFileTemplate()
    {
        await using var h = await Harness.Create("unidentified.mkv");
        await h.Templates.SaveAsync("{bgm.nameCn}");
        await h.Templates.SaveFileTemplateAsync("{bgm.nameCn} E{episode}");
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            db.Add(new MediaSubject { Id = 123, Name = "Original Title", NameCn = "中文作品", Platform = "TV" });
            await db.SaveChangesAsync();
        }

        await h.Update(task =>
        {
            task.SubjectId         = 123;
            task.Episode           = null;
            task.NamingIngredients = null;
        });
        var view = await h.Service.ApplyAsync(h.Task.Id, 0,
                                              new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 2.5m));
        Assert.Equal("中文作品 E02.5.mkv", view.Files.Single().CurrentPath);
        var snapshot = TorrentNamingIngredients.FromJson((await h.Load()).NamingIngredients)!;
        Assert.Null(snapshot.FileTemplate);
        Assert.Equal("中文作品", snapshot.BangumiNameCn);
        // 文件名模板取设置当前值：要素快照保留绑定作品，模板改动立即生效。
        await h.Templates.SaveFileTemplateAsync("changed-{episode}");
        await h.Service.ApplyAsync(h.Task.Id, 0, new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 3.5m));
        Assert.Equal("changed-03.5.mkv", (await h.Load()).Files.Single().CurrentRelativePath);
    }

    [Fact]
    public async Task UnparsedIntakeEmptyEpisodeSnapshot_ManualEpisodeUsesCurrentFileTemplate()
    {
        await using var h = await Harness.Create("unidentified.mkv");
        await h.Update(task =>
        {
            task.Episode = null;
            task.NamingIngredients = new TorrentNamingIngredients("{bgm.nameCn} E{episode}", "中文作品", "", 1, null, null,
                                                                  FileTemplate : "{bgm.nameCn} E{episode}",
                                                                  BangumiNameCn : "中文作品").ToJson();
        });
        await h.Templates.SaveFileTemplateAsync("changed-{episode}");
        var view = await h.Service.ApplyAsync(h.Task.Id, 0,
                                              new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 4.5m));
        Assert.Equal("changed-04.5.mkv", view.Files.Single().CurrentPath);
    }

    [Fact]
    public async Task Preview_UsesCurrentFileTemplateOverSnapshot_AndKeepsTaskIngredientsUnchanged()
    {
        await using var h = await Harness.Create("episode.mkv");
        var before = (await h.Load()).NamingIngredients;
        await h.Templates.SaveFileTemplateAsync("new-{episode}");
        var preview = await h.Service.PreviewAsync(h.Task.Id, 0,
                                                   new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 7m));
        Assert.Contains("new-07", preview.TargetPath);
        Assert.DoesNotContain("E07", preview.TargetPath);
        Assert.Equal(before, (await h.Load()).NamingIngredients);
    }

    [Fact]
    public async Task Apply_UsesCurrentFileTemplateWithoutWritingItBackToTaskSnapshot()
    {
        await using var h = await Harness.Create("episode.mkv");
        var before = (await h.Load()).NamingIngredients;
        await h.Templates.SaveFileTemplateAsync("new-{episode}");
        await h.Service.ApplyAsync(h.Task.Id, 0,
                                   new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 7m));
        var persisted = await h.Load();
        Assert.Equal(before, persisted.NamingIngredients);
        Assert.Equal("new-07.mkv", persisted.Files.Single().CurrentRelativePath);
    }

    [Fact]
    public async Task Apply_RejectsWhenFileTemplateChangedAfterPreview()
    {
        await using var h = await Harness.Create("episode.mkv");
        var preview = await h.Service.PreviewAsync(h.Task.Id, 0,
                                                   new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 7m));
        Assert.Equal("E{episode}", preview.FileTemplate);
        await h.Templates.SaveFileTemplateAsync("changed-{episode}");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.Service.ApplyAsync(h.Task.Id, 0,
                                 new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 7m),
                                 expectedFileTemplate : preview.FileTemplate));
    }

    [Fact]
    public async Task Preview_ReportsOtherSelectedFilesRenamedByTemplateChange()
    {
        await using var h = await Harness.Create("【喵萌奶茶屋】[Test Anime][01][1080p][简日双语].mkv",
                                                 "【喵萌奶茶屋】[Test Anime][02][1080p][简日双语].mkv");
        await h.Templates.SaveFileTemplateAsync("new-{episode}");
        var preview = await h.Service.PreviewAsync(h.Task.Id, 0,
                                                   new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 1m));
        Assert.NotNull(preview.OtherRenames);
        var other = Assert.Single(preview.OtherRenames);
        Assert.Equal(1, other.Index);
        Assert.EndsWith("new-02.mkv", other.TargetPath);
    }

    [Fact]
    public async Task QbAdapter_AddFixesOriginalLayout_AndPreservesProtocolFileIndices()
    {
        var       handler = new ProtocolHandler();
        using var http    = new HttpClient(handler);
        var client = await QBittorrentClient.Create("http://protocol.test", "admin", "password",
                                                    new QBittorrentClientOptions { HttpClient = http, MaxRetries = 1 });
        await using var session = new QbittorrentSession(client);
        Assert.Equal("Ok.", await session.AddTorrentAsync(TestTorrentBytes.Create(), "/downloads", [], null, false));
        Assert.Matches("name=\"?contentLayout\"?(?:\\r\\n|;)", handler.AddBody);
        Assert.Contains("Original", handler.AddBody);
        var files = await session.ListFilesAsync(new string('A', 40));
        Assert.Equal(7, files[0].Index);
        Assert.Equal(3, files[1].Index);
        Assert.Equal(12, files[0].Size);
        await session.SetLocationAsync(new string('A', 40), "/downloads/new");
        Assert.Contains("location=%2Fdownloads%2Fnew", handler.LocationBody);
        Assert.Contains(new string('a', 40), handler.LocationBody);
    }

    [Fact]
    public async Task QbAdapter_ExportTorrentReturnsBytesWithLowercaseHashRequest()
    {
        var       handler = new ProtocolHandler();
        using var http    = new HttpClient(handler);
        var client = await QBittorrentClient.Create("http://protocol.test", "admin", "password",
                                                    new QBittorrentClientOptions { HttpClient = http, MaxRetries = 1 });
        await using var session  = new QbittorrentSession(client);
        var             exported = await session.ExportTorrentAsync(new string('A', 40));
        Assert.Equal("d4:infod4:name4:testee", Encoding.UTF8.GetString(exported));
        Assert.Contains(new string('a', 40), handler.ExportBody);
        Assert.DoesNotContain(new string('A', 40), handler.ExportBody);
    }

    [Fact]
    public async Task QbAdapter_ExportTorrentTranslatesOldServerVersionToNotSupported()
    {
        var       handler = new ProtocolHandler { WebApiVersion = "2.8.2" };
        using var http    = new HttpClient(handler);
        var client = await QBittorrentClient.Create("http://protocol.test", "admin", "password",
                                                    new QBittorrentClientOptions { HttpClient = http, MaxRetries = 1 });
        await using var session = new QbittorrentSession(client);
        var exception =
            await Assert.ThrowsAsync<NotSupportedException>(() => session.ExportTorrentAsync(new string('A', 40)));
        var notSupported = Assert.IsType<QbittorrentNotSupportedException>(exception.InnerException);
        Assert.Equal(new ApiVersion(2, 8, 14), notSupported.RequiredVersion);
        Assert.Equal(new ApiVersion(2, 8, 2), notSupported.CurrentVersion);
        Assert.Contains("export", notSupported.Endpoint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refresh_ArchivedCompletedExternalRenameKeepsIdentityAndSyncsPublishedPath()
    {
        const string original = "作品/E07 mikan.mp4";
        const string renamed  = "作品/E07.mp4";
        const string root     = "/downloads/Media/Anime";
        await using var h = await Harness.Create(original);
        await h.Service.InitializeAsync(h.Task.Id);

        var remoteBefore = Assert.Single(h.Store.FileIdentities[h.Task.InfoHash]);
        Assert.Equal("Original/" + original, remoteBefore.Path);
        Guid fileId;
        int  fileIndex;
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var task = await db.DownloadTasks.Include(task => task.Files).SingleAsync();
            task.Status = DownloadTaskStatus.Completed;
            var file = task.Files.Single();
            fileId                         = file.Id;
            fileIndex                      = file.FileIndex;
            file.CurrentRelativePath       = original;
            file.PublishedRelativePath     = original;
            file.PublishedPath             = root + "/" + original;
            file.EpisodeNumberOverride     = 7m;
            file.AnimeRelativePathOverride = "Manual/E07.mkv";
            file.IsManualOverride          = true;
            await db.SaveChangesAsync();
        }

        // qB 外部改名：hash、index 与字节数均保持不变。
        h.Store.FileIdentities[h.Task.InfoHash] = [remoteBefore with { Path = renamed }];
        var view      = await h.Service.RefreshAsync(h.Task.Id);
        var refreshed = Assert.Single(view.Files);
        Assert.Equal(renamed, refreshed.CurrentPath);
        Assert.Equal("Original/" + original, refreshed.OriginalPath);
        Assert.Equal(remoteBefore.Size, refreshed.Size);

        var afterRefresh = await h.Load();
        var persisted    = afterRefresh.Files.Single();
        Assert.Equal(DownloadTaskStatus.Completed, afterRefresh.Status);
        Assert.Equal(fileId, persisted.Id);
        Assert.Equal(fileIndex, persisted.FileIndex);
        Assert.Equal("Original/" + original, persisted.OriginalRelativePath);
        Assert.Equal(renamed, persisted.CurrentRelativePath);
        Assert.Equal(renamed, persisted.PublishedRelativePath);
        Assert.Equal(root + "/" + renamed, persisted.PublishedPath);
        Assert.True(persisted.IsManualOverride);
        Assert.Equal(7m, persisted.EpisodeNumberOverride);
        Assert.Equal("Manual/E07.mkv", persisted.AnimeRelativePathOverride);
        Assert.Empty(h.Store.RenameFileCalls);
        Assert.Empty(h.Store.RenameFolderCalls);
        Assert.Empty(h.Store.RenameCalls);
        Assert.Empty(h.Store.SetLocationCalls);

        var preview = await h.Service.PreviewAsync(h.Task.Id, fileIndex,
                                                   new DownloadFileEditRequest(DownloadFileKind.Anime,
                                                                               Episode : 7m,
                                                                               AnimeRelativePath : "Manual/E07.mkv"));
        Assert.Equal(root + "/" + renamed, preview.CurrentPath.Replace('\\', '/'));
        var taskAfterPreview = await h.Load();
        var afterPreview     = taskAfterPreview.Files.Single();
        Assert.Equal(DownloadTaskStatus.Completed, taskAfterPreview.Status);
        Assert.Equal(renamed, afterPreview.CurrentRelativePath);
        Assert.Equal(fileId, afterPreview.Id);
        Assert.Equal(fileIndex, afterPreview.FileIndex);
        Assert.Equal("Original/" + original, afterPreview.OriginalRelativePath);
        Assert.True(afterPreview.IsManualOverride);
        Assert.Equal(7m, afterPreview.EpisodeNumberOverride);
        Assert.Equal("Manual/E07.mkv", afterPreview.AnimeRelativePathOverride);
        Assert.Empty(h.Store.RenameFileCalls);
        Assert.Empty(h.Store.RenameFolderCalls);
        Assert.Empty(h.Store.RenameCalls);
        Assert.Empty(h.Store.SetLocationCalls);
    }

    [Fact]
    public async Task Refresh_CaseOnlyRenameUpdatesExactCurrentPathAndPreviewSource()
    {
        const string original       = "E07.MP4";
        const string renamed        = "Original/E07.mp4";
        const string expectedSource = "/downloads/Media/Anime/" + renamed;
        await using var h = await Harness.Create(original);
        await h.Service.InitializeAsync(h.Task.Id);
        var remoteBefore = Assert.Single(h.Store.FileIdentities[h.Task.InfoHash]);
        Assert.Equal("Original/" + original, remoteBefore.Path);

        h.Store.FileIdentities[h.Task.InfoHash] = [remoteBefore with { Path = renamed }];
        var view = await h.Service.RefreshAsync(h.Task.Id);
        Assert.Equal(renamed, Assert.Single(view.Files).CurrentPath);

        var persisted = (await h.Load()).Files.Single();
        Assert.Equal(renamed, persisted.CurrentRelativePath);
        Assert.Equal(renamed, persisted.PublishedRelativePath);
        Assert.Equal(expectedSource, persisted.PublishedPath);
        h.AssertNoRemoteWrites();

        var preview = await h.Service.PreviewAsync(h.Task.Id, persisted.FileIndex,
                                                   new DownloadFileEditRequest(DownloadFileKind.Anime, Episode : 7m));
        Assert.Equal(expectedSource, preview.CurrentPath.Replace('\\', '/'));
    }

    [Fact]
    public async Task Refresh_ReversedRemoteResponseStillMatchesByOriginalPathIndex()
    {
        const string first  = "E07.mkv";
        const string second = "E08.mkv";
        await using var h = await Harness.CreateWithFiles((first, 1024), (second, 2048));
        await h.Service.InitializeAsync(h.Task.Id);

        // qB index 必须从种子字节推导，刷新按 index/大小匹配而不是响应数组位置。
        Assert.True(TorrentDownloadPolicy.TryLoad(h.Task.TorrentFile, out var torrent, out var isMultiFile));
        var indices = TorrentDownloadPolicy.GetQbittorrentFileIndices(h.Task.TorrentFile, torrent, isMultiFile);
        Assert.Equal(0, indices["Original/" + first]);
        Assert.Equal(1, indices["Original/" + second]);
        h.Store.FileIdentities[h.Task.InfoHash] =
        [
            new TorrentFileSnapshot(indices["Original/" + second], "Original/renamed-E08.mkv", 2048),
            new TorrentFileSnapshot(indices["Original/" + first],  "Original/renamed-E07.mkv", 1024)
        ];

        var view = await h.Service.RefreshAsync(h.Task.Id);
        Assert.Equal("Original/renamed-E07.mkv",
                     view.Files.Single(file => file.OriginalPath == "Original/" + first).CurrentPath);
        Assert.Equal("Original/renamed-E08.mkv",
                     view.Files.Single(file => file.OriginalPath == "Original/" + second).CurrentPath);
        Assert.Equal(2048, view.Files.Single(file => file.OriginalPath == "Original/" + second).Size);
        h.AssertNoRemoteWrites();
    }

    [Theory]
    [InlineData("wrong-size")]
    [InlineData("extra")]
    [InlineData("missing")]
    [InlineData("duplicate-index")]
    [InlineData("absolute-path")]
    [InlineData("trailing-whitespace-path")]
    [InlineData("hash-mismatch")]
    [InlineData("list-failure")]
    [InlineData("missing-torrent")]
    [InlineData("pending-rename")]
    [InlineData("save-root-change")]
    [InlineData("save-root-change-after-list")]
    [InlineData("torrent-moving")]
    public async Task Refresh_InvalidRemoteManifestRejectsWithoutPersisting(string invalid)
    {
        await using var h = await Harness.CreateWithFiles(("one.mkv", 1024), ("two.mkv", 2048));
        await h.Service.InitializeAsync(h.Task.Id);
        var originalIdentities = h.Store.FileIdentities[h.Task.InfoHash].ToList();
        switch (invalid)
        {
            case "wrong-size" :
                h.Store.FileIdentities[h.Task.InfoHash][0] = originalIdentities[0] with { Size = 9999 };
                break;
            case "extra" :
                h.Store.FileIdentities[h.Task.InfoHash].Add(new TorrentFileSnapshot(90, ".pad/123", 123));
                break;
            case "missing" :
                h.Store.FileIdentities[h.Task.InfoHash].RemoveAt(1);
                break;
            case "duplicate-index" :
                h.Store.FileIdentities[h.Task.InfoHash] =
                [
                    originalIdentities[0] with { Index = 7 },
                    originalIdentities[1] with { Index = 7 }
                ];
                break;
            case "absolute-path" :
                h.Store.FileIdentities[h.Task.InfoHash][0] = originalIdentities[0] with { Path = "/escape.mkv" };
                break;
            case "trailing-whitespace-path" :
                h.Store.FileIdentities[h.Task.InfoHash][0] =
                    originalIdentities[0] with { Path = "Original/one.mkv " };
                break;
            case "hash-mismatch" :
                await h.Update(task => task.TorrentFile = []);
                h.Store.ExportedTorrents[h.Task.InfoHash] = TestTorrentBytes.Create("Different Name");
                break;
            case "list-failure" :
                h.Sessions.SessionConfigurator = session =>
                    session.BeforeListFilesAsync = _ => throw new QbittorrentException("模拟读取文件清单失败");
                break;
            case "missing-torrent" :
                h.Sessions.SessionConfigurator = session =>
                    session.BeforeListFilesAsync = hash =>
                    {
                        h.Store.HiddenTorrents.Add(hash);
                        throw new QbittorrentException("模拟读取文件清单失败");
                    };
                break;
            case "pending-rename" :
                await using (var db = await h.Factory.CreateDbContextAsync())
                {
                    var task = await db.DownloadTasks.Include(task => task.Files).SingleAsync();
                    task.Files.First().PendingRenameTo = "Archived/0.mkv";
                    await db.SaveChangesAsync();
                }

                break;
            case "save-root-change" :
                h.Store.Torrents[h.Task.InfoHash] =
                    h.Store.Torrents[h.Task.InfoHash] with { SavePath = "/moved/elsewhere" };
                break;
            case "save-root-change-after-list" :
                // 首次快照通过后、清单返回前换根；新文件名仍能按原 index 与大小通过现有校验。
                h.Sessions.SessionConfigurator = session =>
                    session.BeforeListFilesAsync = hash =>
                    {
                        h.Store.Torrents[hash] =
                            h.Store.Torrents[hash] with { SavePath = "/moved/elsewhere" };
                        h.Store.FileIdentities[hash] =
                        [
                            originalIdentities[0] with { Path = "Original/renamed-one.mkv" },
                            originalIdentities[1] with { Path = "Original/renamed-two.mkv" }
                        ];
                        return Task.CompletedTask;
                    };
                break;
            case "torrent-moving" :
                h.Store.Torrents[h.Task.InfoHash] =
                    h.Store.Torrents[h.Task.InfoHash] with { IsMoving = true };
                break;
        }

        var before        = await h.Load();
        var filesBefore   = SnapshotFiles(before);
        var torrentBefore = before.TorrentFile;
        switch (invalid)
        {
            case "pending-rename" :
                await Assert.ThrowsAsync<InvalidOperationException>(() => h.Service.RefreshAsync(h.Task.Id));
                break;
            case "list-failure" :
                await Assert.ThrowsAsync<QbittorrentException>(() => h.Service.RefreshAsync(h.Task.Id));
                break;
            case "missing-torrent" :
                await Assert.ThrowsAsync<TorrentMissingException>(() => h.Service.RefreshAsync(h.Task.Id));
                break;
            default :
                await Assert.ThrowsAsync<DownloadFileIdentityException>(() => h.Service.RefreshAsync(h.Task.Id));
                break;
        }

        var after = await h.Load();
        Assert.Equal(filesBefore, SnapshotFiles(after));
        Assert.Equal(torrentBefore, after.TorrentFile);
        h.AssertNoRemoteWrites();
    }

    private sealed record RefreshFileSnapshot(
        int FileIndex, string OriginalRelativePath, string CurrentRelativePath, long Size,
        string? PublishedRelativePath, string? PublishedPath, DownloadFileKind Kind,
        decimal? EpisodeNumberOverride, decimal? EpisodeEndOverride, string? AnimeRelativePathOverride,
        bool IsManualOverride, string ClassificationReason, bool IsSelectedForDownload,
        string? SelectionReason, Guid? SupersededByTaskId, string? VerificationOutcome,
        string? VerificationPath, string? PendingRenameFrom, string? PendingRenameTo,
        DateTimeOffset UpdatedAtUtc);

    private static IReadOnlyList<RefreshFileSnapshot> SnapshotFiles(DownloadTask task) =>
        task.Files.OrderBy(file => file.FileIndex)
            .Select(file => new RefreshFileSnapshot(
                file.FileIndex, file.OriginalRelativePath, file.CurrentRelativePath, file.Size,
                file.PublishedRelativePath, file.PublishedPath, file.Kind,
                file.EpisodeNumberOverride, file.EpisodeEndOverride, file.AnimeRelativePathOverride,
                file.IsManualOverride, file.ClassificationReason, file.IsSelectedForDownload,
                file.SelectionReason, file.SupersededByTaskId, file.VerificationOutcome,
                file.VerificationPath, file.PendingRenameFrom, file.PendingRenameTo,
                file.UpdatedAtUtc)).ToList();

    private sealed class ProtocolHandler : HttpMessageHandler
    {
        /// <summary>服务器 WebAPI 版本应答，默认新版；旧版本用于验证端点版本门槛的异常翻译。</summary>
        public string WebApiVersion { get; set; } = "2.11.2";

        public string AddBody      { get; private set; } = "";
        public string LocationBody { get; private set; } = "";
        public string ExportBody   { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                                                                     CancellationToken  cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var text = path.EndsWith("auth/login") ? "Ok."
                : path.EndsWith("webapiVersion")   ? WebApiVersion : "v5.0.0";
            if (path.EndsWith("torrents/add"))
            {
                AddBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                text    = "Ok.";
            }

            if (path.EndsWith("torrents/files"))
                text =
                    "[{\"index\":7,\"name\":\"seven.mkv\",\"size\":12},{\"index\":3,\"name\":\"three.mkv\",\"size\":99}]";
            if (path.EndsWith("torrents/setLocation"))
            {
                LocationBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                text         = "";
            }

            if (path.EndsWith("torrents/export"))
            {
                ExportBody = request.RequestUri.Query +
                             (request.Content is null
                                 ? ""
                                 : await request.Content.ReadAsStringAsync(cancellationToken));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.UTF8.GetBytes("d4:infod4:name4:testee"))
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) };
        }
    }

    private sealed class FailSaveInterceptor : SaveChangesInterceptor
    {
        public bool Enabled { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData      eventData,
                                                                              InterceptionResult<int> result,
                                                                              CancellationToken cancellationToken =
                                                                                  default)
        {
            if (Enabled) throw new DbUpdateException("Injected acknowledgement save failure");
            return ValueTask.FromResult(result);
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _path =
            Path.Combine(Path.GetTempPath(), "mm-files-" + Guid.NewGuid().ToString("N") + ".db");

        public FailSaveInterceptor                     FailSave    { get; }              = new();
        public IDbContextFactory<ApplicationDbContext> Factory     { get; private set; } = null!;
        public FakeTorrentStore                        Store       { get; }              = new();
        public FakeQbittorrentSessionFactory           Sessions    { get; private set; } = null!;
        public DownloadCoordinationGate                Gate        { get; }              = new();
        public MemoryApplicationSettingStore           Settings    { get; }              = new();
        public DownloadDirectorySettingsStore          Directories { get; private set; } = null!;
        public NamingTemplateStore                     Templates   { get; private set; } = null!;
        public DownloadFileService                     Service     { get; private set; } = null!;
        public DownloadTask                            Task        { get; private set; } = null!;

        public ValueTask DisposeAsync()
        {
            File.Delete(_path);
            return ValueTask.CompletedTask;
        }

        /// <summary>准备已完成的测试文件内容，归档仍由正式执行入口推进。</summary>
        public async Task CompleteTestContentAsync()
        {
            Store.FileIdentities[Task.InfoHash] = Store.FileIdentities[Task.InfoHash]
                                                       .Select(file => file with { Progress = 1 }).ToList();
            await Service.InitializeAsync(Task.Id);
        }

        /// <summary>断言远端零写操作：改名、移动、暂停与启动调用全部为空（元数据恢复路径专用）。</summary>
        public void AssertNoRemoteWrites()
        {
            Assert.Empty(Store.RenameFileCalls);
            Assert.Empty(Store.SetLocationCalls);
            Assert.Empty(Store.PauseCalls);
            Assert.Empty(Store.ResumeCalls);
        }

        public static Task<Harness> Create(params string[] names) =>
            CreateWithFiles(names.Select((name, index) => (name, 1024L + index)).ToArray());

        public static async Task<Harness> CreateWithFiles(params (string Path, long Size)[] files)
        {
            var h = new Harness();
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                         .UseSqlite("Data Source=" + h._path + ";Pooling=False")
                         .AddInterceptors(h.FailSave).Options;
            h.Factory  = new PooledDbContextFactory<ApplicationDbContext>(options);
            h.Sessions = new FakeQbittorrentSessionFactory(h.Store);
            var parser = new AniParser();
            h.Directories = new DownloadDirectorySettingsStore(h.Settings);
            h.Templates   = new NamingTemplateStore(h.Settings);
            // 文件名模板取自当前设置：与下方任务快照的 FileTemplate 保持一致，模拟任务登记时的设置。
            await h.Templates.SaveFileTemplateAsync("E{episode}");
            h.Service = new DownloadFileService(h.Factory, h.Gate, h.Sessions, h.Directories, h.Templates,
                                                new DownloadFileClassificationPolicy(parser), parser,
                                                new ReleaseNamePreviewPolicy(),
                                                new SubjectEpisodeCorrectionPolicy(), TimeProvider.System);
            var bytes = MultiTorrent(files);
            Assert.True(TorrentDownloadPolicy.TryLoad(bytes, out var torrent, out _));
            var infoHash = torrent.InfoHashes.V1!.ToHex().ToLowerInvariant();
            h.Task = new DownloadTask
            {
                Id = Guid.NewGuid(), InfoHash = infoHash, TorrentFile = bytes, SavePath = "/downloads/Media/Anime",
                DownloadRootPath = "/downloads", MediaDirectory = "Media/Anime", SeedDirectory = "Seed",
                NamingSnapshot = "Anime", Episode = 1, Status = DownloadTaskStatus.Downloading,
                NamingIngredients =
                    new TorrentNamingIngredients("{title}", "Anime", "01", 1, null, null, FileTemplate : "E{episode}")
                       .ToJson()
            };
            await using (var db = await h.Factory.CreateDbContextAsync())
            {
                await db.Database.EnsureCreatedAsync();
                db.Add(h.Task);
                await db.SaveChangesAsync();
            }

            h.Store.AddTorrent(infoHash, "Original", QbittorrentTorrentCategory.Seeding, 1, h.Task.SavePath);
            h.Store.FileIdentities[infoHash] =
                files.Select((file, i) => new TorrentFileSnapshot(i, "Original/" + file.Path, file.Size)).ToList();
            return h;
        }

        public async Task<DownloadTask> Load()
        {
            await using var db = await Factory.CreateDbContextAsync();
            return await db.DownloadTasks.Include(task => task.Files).AsNoTracking()
                           .SingleAsync(task => task.Id == Task.Id);
        }

        public async Task Update(Action<DownloadTask> update)
        {
            await using var db   = await Factory.CreateDbContextAsync();
            var             task = await db.DownloadTasks.SingleAsync(task => task.Id == Task.Id);
            update(task);
            await db.SaveChangesAsync();
        }

        private static byte[] MultiTorrent((string Path, long Size)[] entries)
        {
            static string B(string text) => Encoding.UTF8.GetByteCount(text) + ":" + text;

            var files = string.Concat(entries.Select(file =>
                                                         "d6:lengthi" + file.Size + "e4:pathl" +
                                                         string.Concat(file.Path.Split('/').Select(B)) + "ee"));
            var pieceCount = (entries.Sum(file => file.Size) + 16383) / 16384;
            var pieces     = new string('0', checked((int)pieceCount * 20));
            return Encoding.UTF8.GetBytes("d4:infod5:filesl"                                + files     +
                                          "e4:name8:Original12:piece lengthi16384e6:pieces" + B(pieces) + "ee");
        }
    }
}
