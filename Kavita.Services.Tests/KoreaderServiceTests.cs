using System.IO.Abstractions.TestingHelpers;
using Kavita.API.Database;
using Kavita.API.Services;
using Kavita.API.Services.Reading;
using Kavita.Database;
using Kavita.Database.Tests;
using Kavita.Models.Builders;
using Kavita.Models.DTOs.Koreader;
using Kavita.Models.DTOs.Progress;
using Kavita.Models.Entities;
using Kavita.Models.Entities.Enums;
using Kavita.Models.Entities.Progress;
using Kavita.Services.Builders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit.Abstractions;

namespace Kavita.Services.Tests;

public class KoreaderServiceTests(ITestOutputHelper helper) : AbstractDbTest(helper)
{
    private const string Hash = "1b84303b9637e1094be1d3ef0b60582d";
    private const string Exact = "/body/DocFragment[24]/body/div/div[2]/p[54]/text()[2].105";
    private const string ExactScrollId = "//body/div/div[2]/p[54]";

    private readonly MockFileSystem _fs = new();

    private async Task<(KoreaderService, DataContext, int userId, int chapterId)> Setup()
    {
        var (unitOfWork, context, _) = await CreateDatabase();
        var lib = await context.Library.FirstAsync();
        var file = new MangaFileBuilder("/books/a.epub", MangaFormat.Epub, 117).Build();
        file.KoreaderHash = Hash.ToUpper();
        var chapter = new ChapterBuilder("1").WithPages(117).WithFile(file).Build();
        context.Series.Add(new SeriesBuilder("Book").WithLibraryId(lib.Id)
            .WithVolume(new VolumeBuilder("1").WithChapter(chapter).Build()).Build());
        var user = new AppUserBuilder("koreader", "koreader@localhost").WithLibrary(lib).Build();
        context.AppUser.Add(user);
        await context.SaveChangesAsync();

        // Only the progress row matters here, so write it directly
        var reader = Substitute.For<IReaderService>();
        reader.SaveReadingProgress(Arg.Any<ProgressDto>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<bool>())
            .Returns(async call => { await SetProgress(context, call.ArgAt<int>(1), call.Arg<ProgressDto>()); return true; });

        var directoryService = Substitute.For<IDirectoryService>();
        directoryService.FileSystem.Returns(_fs);
        directoryService.ConfigDirectory.Returns("/config");
        var store = new KoreaderPositionStore(directoryService, Substitute.For<ILogger<KoreaderPositionStore>>());
        var service = new KoreaderService(reader, unitOfWork, Substitute.For<ILocalizationService>(), store,
            Substitute.For<ILogger<KoreaderService>>());
        return (service, context, user.Id, chapter.Id);
    }

    private static async Task SetProgress(DataContext context, int userId, ProgressDto dto)
    {
        var row = await context.AppUserProgresses.FirstOrDefaultAsync(p => p.ChapterId == dto.ChapterId && p.AppUserId == userId);
        if (row == null)
        {
            row = new AppUserProgress { AppUserId = userId, ChapterId = dto.ChapterId, VolumeId = dto.VolumeId, SeriesId = dto.SeriesId, LibraryId = dto.LibraryId };
            context.AppUserProgresses.Add(row);
        }
        row.PagesRead = dto.PageNum;
        row.BookScrollId = dto.BookScrollId;
        await context.SaveChangesAsync();
    }

    private static Task Move(DataContext context, int userId, int chapterId, int page, string? scrollId) =>
        SetProgress(context, userId, new ProgressDto { ChapterId = chapterId, VolumeId = 1, SeriesId = 1, LibraryId = 1, PageNum = page, BookScrollId = scrollId });

    private static KoreaderBookDto Sync(string progress = Exact, float percentage = 0.2031f) =>
        new() { document = Hash, progress = progress, percentage = percentage, device = "Kindle", device_id = "x" };

    [Fact]
    public async Task GetProgress_ReturnsTheExactPositionThatWasSent()
    {
        var (service, _, userId, _) = await Setup();

        await service.SaveProgress(Sync(), userId);
        var result = await service.GetProgress(Hash, userId);

        Assert.Equal(Exact, result.progress);
        Assert.Equal(0.2031f, result.percentage);
        Assert.Single(_fs.AllFiles, f => f.Contains("koreader-positions"));
    }

    [Fact]
    public async Task GetProgress_SectionOnlyUpdateInSameSection_KeepsExactPosition()
    {
        var (service, context, userId, chapterId) = await Setup();
        await service.SaveProgress(Sync(), userId);

        await Move(context, userId, chapterId, 23, null);

        Assert.Equal(Exact, (await service.GetProgress(Hash, userId)).progress);
    }

    [Theory]
    [InlineData(23, "//body/div/div[2]/p[90]", "/body/DocFragment[24]/body/div/div[2]/p[90].0")]
    [InlineData(24, null, "/body/DocFragment[25].0")]
    [InlineData(22, ExactScrollId, "/body/DocFragment[23]/body/div/div[2]/p[54].0")]
    [InlineData(117, null, "/body/DocFragment[117].0")]
    public async Task GetProgress_ProgressMovedElsewhere_UsesKavitaProgress(int page, string? scrollId, string expected)
    {
        var (service, context, userId, chapterId) = await Setup();
        await service.SaveProgress(Sync(), userId);

        await Move(context, userId, chapterId, page, scrollId);
        var result = await service.GetProgress(Hash, userId);

        Assert.Equal(expected, result.progress);
        Assert.Equal(page / 117f, result.percentage);
    }

    [Fact]
    public async Task GetProgress_LaterSyncReplacesEarlierOne()
    {
        var (service, _, userId, _) = await Setup();
        await service.SaveProgress(Sync(), userId);
        const string next = "/body/DocFragment[24]/body/div/div[2]/p[54]/text()[2].410";

        await service.SaveProgress(Sync(next, 0.2035f), userId);

        Assert.Equal(next, (await service.GetProgress(Hash, userId)).progress);
    }

    [Theory]
    [InlineData("garbage", 0.5f)]
    [InlineData("5", 0.5f)]
    [InlineData("#_doc_fragment_24", 0.2f)]
    [InlineData("/body/DocFragment[999].0", 0.2f)]
    [InlineData("/body/DocFragment[0].0", 0.2f)]
    [InlineData("/body/DocFragment[24]/body/div/p[1]/text().0", 7.5f)]
    public async Task GetProgress_NeverReturnsAnInvalidPosition(string progress, float percentage)
    {
        var (service, _, userId, _) = await Setup();

        await service.SaveProgress(Sync(progress, percentage), userId);
        var result = await service.GetProgress(Hash, userId);

        Assert.StartsWith("/body/DocFragment[", result.progress);
        Assert.DoesNotContain("999", result.progress);
        Assert.InRange(result.percentage, 0, 1);
    }

    [Fact]
    public async Task GetProgress_FirstSection_KeepsExactPositionUntilTheBookIsRestarted()
    {
        var (service, context, userId, chapterId) = await Setup();
        const string first = "/body/DocFragment[1]/body/div/div[2]/p[8]/text().40";
        await service.SaveProgress(Sync(first, 0.012f), userId);
        Assert.Equal(first, (await service.GetProgress(Hash, userId)).progress);

        await Task.Delay(20);
        var row = await context.AppUserProgresses.SingleAsync(p => p.ChapterId == chapterId);
        row.BookScrollId = null;
        row.LastModifiedUtc = DateTime.UtcNow;
        await context.SaveChangesAsync();

        Assert.Equal("/body/DocFragment[1].0", (await service.GetProgress(Hash, userId)).progress);
    }

    [Fact]
    public async Task GetProgress_DamagedPositionFile_FallsBack()
    {
        var (service, _, userId, _) = await Setup();
        await service.SaveProgress(Sync(), userId);
        _fs.File.WriteAllText(_fs.AllFiles.Single(f => f.Contains("koreader-positions")), "{broken");

        Assert.Equal("/body/DocFragment[24]/body/div/div[2]/p[54].0", (await service.GetProgress(Hash, userId)).progress);
    }

    [Fact]
    public async Task SaveProgress_SectionOnlyPosition_DropsPreviousScrollId()
    {
        var (service, context, userId, chapterId) = await Setup();
        await service.SaveProgress(Sync(), userId);

        await service.SaveProgress(Sync("/body/DocFragment[30].0", 0.25f), userId);

        var row = await context.AppUserProgresses.SingleAsync(p => p.ChapterId == chapterId);
        Assert.Equal(29, row.PagesRead);
        Assert.Null(row.BookScrollId);
    }

    [Theory]
    [InlineData(DateTimeKind.Utc)]
    [InlineData(DateTimeKind.Unspecified)] // what EF returns
    public void Timestamp_IsUtcRegardlessOfServerTimeZone(DateTimeKind kind)
    {
        var dto = new KoreaderBookDtoBuilder(Hash)
            .WithTimestamp(new DateTime(2026, 12, 17, 16, 42, 31, kind)).Build();

        Assert.Equal(1797525751, dto.timestamp);
    }
}
