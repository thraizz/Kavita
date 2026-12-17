using System;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Kavita.API.Database;
using Kavita.API.Services;
using Kavita.API.Services.Reading;
using Kavita.Common;
using Kavita.Common.Extensions;
using Kavita.Models.Builders;
using Kavita.Models.DTOs.Koreader;
using Kavita.Models.DTOs.Progress;
using Kavita.Models.Entities.Enums;
using Kavita.Services.Helpers;
using Microsoft.Extensions.Logging;

namespace Kavita.Services;

public class KoreaderService(
    IReaderService readerService,
    IUnitOfWork unitOfWork,
    ILocalizationService localizationService,
    IKoreaderPositionStore positionStore,
    ILogger<KoreaderService> logger)
    : IKoreaderService
{
    /// <summary>
    /// Given a Koreader hash, locate the underlying file and generate/update a progress event.
    /// </summary>
    /// <param name="koreaderBookDto"></param>
    /// <param name="userId"></param>
    /// <param name="ct"></param>
    public async Task SaveProgress(KoreaderBookDto koreaderBookDto, int userId, CancellationToken ct = default)
    {
        logger.LogDebug("Saving KOReader progress for User ({UserId}): {KoreaderProgress} - {KoreaderHash}",
            userId, koreaderBookDto.progress.Sanitize(), koreaderBookDto.document.Sanitize());
        var file = await unitOfWork.MangaFileRepository.GetByKoreaderHash(koreaderBookDto.document, ct);
        if (file == null)
        {
            logger.LogWarning("KOReader progress for unknown book: {BookHash}. Run a force scan on the series to generate KOReader hashes", koreaderBookDto.document.Sanitize());
            throw new KavitaException(await localizationService.TranslateAsync(userId, "file-missing"));
        }

        var userProgressDto = await unitOfWork.AppUserProgressRepository.GetUserProgressDtoAsync(file.ChapterId, userId, ct);
        if (userProgressDto == null)
        {
            var chapterDto = await unitOfWork.ChapterRepository.GetChapterDtoAsync(file.ChapterId, userId, ct);
            if (chapterDto == null) throw new KavitaException(await localizationService.TranslateAsync(userId, "chapter-doesnt-exist"));

            var volumeDto = await unitOfWork.VolumeRepository.GetVolumeByIdAsync(chapterDto.VolumeId, ct: ct);
            if (volumeDto == null) throw new KavitaException(await localizationService.TranslateAsync(userId, "volume-doesnt-exist"));

            var seriesDto = await unitOfWork.SeriesRepository.GetSeriesDtoByIdAsync(volumeDto.SeriesId, userId, ct);
            if (seriesDto == null) throw new KavitaException(await localizationService.TranslateAsync(userId, "series-doesnt-exist"));

            userProgressDto = new ProgressDto()
            {
                PageNum = 0, // This is updated in KoreaderHelper.UpdateProgressDto
                ChapterId = file.ChapterId,
                VolumeId = chapterDto.VolumeId,
                SeriesId = seriesDto.Id,
                LibraryId = seriesDto.LibraryId
            };
        }

        // Update the bookScrollId if possible
        var reportedProgress = koreaderBookDto.progress;
        KoreaderHelper.UpdateProgressDto(userProgressDto, koreaderBookDto.progress);
        if (userProgressDto.PageNum < 0 || (file.Pages > 0 && userProgressDto.PageNum > file.Pages))
        {
            // Saving would cap it to the last page and mark the book as read
            logger.LogWarning("Ignoring KOReader progress outside of the book: {KoreaderProgress}", reportedProgress.Sanitize());
            return;
        }
        KoreaderHelper.MarkFinishedAtEnd(userProgressDto, file.Pages, koreaderBookDto.percentage, file.Format);

        logger.LogDebug("Converted KOReader progress from {ProgressEncoding} to Page {PageNum} with ScrollId: {ScrollId}. For Chapter {ChapterId} in Series {SeriesId}",
            reportedProgress.Sanitize(), userProgressDto.PageNum, userProgressDto.BookScrollId?.Sanitize() ?? string.Empty,
            userProgressDto.ChapterId, userProgressDto.SeriesId);

        // Normal saving from kavita will be //body/h2[1]
        if (!await readerService.SaveReadingProgress(userProgressDto, userId, countFromPreviousProgress: true)) return;

        if (file.Format == MangaFormat.Epub && KoreaderPosition.IsValid(reportedProgress, koreaderBookDto.percentage, file.Pages))
        {
            await positionStore.Save(userId, file.ChapterId, new KoreaderPosition(koreaderBookDto.document, reportedProgress,
                koreaderBookDto.percentage, userProgressDto.PageNum, userProgressDto.BookScrollId, DateTime.UtcNow), ct);
        }

        if (HardcoverSyncService.Token != null)
        {
            var percentage = koreaderBookDto.percentage > 0 ? koreaderBookDto.percentage
                : file.Pages > 0 ? (float) userProgressDto.PageNum / file.Pages : 0;
            BackgroundJob.Enqueue<HardcoverSyncService>(s => s.SyncProgress(file.ChapterId, percentage));
        }
    }

    /// <summary>
    /// Returns a Koreader Dto representing the current book and the progress within
    /// </summary>
    /// <param name="bookHash"></param>
    /// <param name="userId"></param>
    /// <param name="ct"></param>
    /// <returns></returns>
    public async Task<KoreaderBookDto> GetProgress(string bookHash, int userId, CancellationToken ct = default)
    {
        var settingsDto = await unitOfWork.SettingsRepository.GetSettingsDtoAsync(ct);

        var file = await unitOfWork.MangaFileRepository.GetByKoreaderHash(bookHash, ct);
        if (file == null)
        {
            logger.LogWarning("KOReader progress for unknown book: {BookHash}. Run a force scan on the series to generate KOReader hashes", bookHash.Sanitize());
            throw new KavitaException(await localizationService.TranslateAsync(userId, "file-missing"));
        }

        var progressDto = await unitOfWork.AppUserProgressRepository.GetUserProgressDtoAsync(file.ChapterId, userId, ct);

        // Non-epubs use the pageNum as the progress. KOReader is 1-index based
        var koreaderProgress = $"{(progressDto == null ? 0 : Math.Min(progressDto.PageNum + 1, Math.Max(file.Pages, 1)))}";
        if (file.Format == MangaFormat.Epub)
        {
            koreaderProgress = KoreaderHelper.GetKoreaderPosition(progressDto, file.Pages);
        }

        // Prefer the exact position a KOReader client sent, as long as nothing has moved the progress since
        var exact = file.Format == MangaFormat.Epub ? await positionStore.Get(userId, file.ChapterId, ct) : null;
        if (exact != null && !exact.Matches(bookHash, progressDto)) exact = null;

        var response = new KoreaderBookDtoBuilder(bookHash)
            .WithProgress(exact?.Progress ?? koreaderProgress)
            .WithPercentage(progressDto?.PageNum, file.Pages)
            .WithDeviceId(settingsDto.InstallId, userId)
            .WithTimestamp(exact != null && exact.UpdatedUtc > progressDto!.LastModifiedUtc ? exact.UpdatedUtc : progressDto?.LastModifiedUtc)
            .Build();
        if (exact is { Percentage: > 0 }) response.percentage = exact.Percentage;

        logger.LogDebug("Responding to KOReader with Page {PageNum}, Scroll Id: {ScrollId}, and Progress: {Progress}",
            progressDto?.PageNum, response.progress.Sanitize(), response.percentage);


        return response;
    }
}
