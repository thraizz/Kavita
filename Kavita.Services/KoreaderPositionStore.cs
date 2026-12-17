using System;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Kavita.API.Services;
using Kavita.Models.DTOs.Progress;
using Microsoft.Extensions.Logging;

namespace Kavita.Services;

/// <summary>The position exactly as the KOReader client sent it, plus the Kavita progress it was converted to.</summary>
public record KoreaderPosition(string Document, string Progress, float Percentage, int PageNum, string? BookScrollId, DateTime UpdatedUtc)
{
    /// <summary>
    /// True while Kavita's progress still points at this place. Progress without a scroll id only says "somewhere in
    /// this section" (some API clients never send one), which does not contradict the exact position.
    /// Page 0 is also what "mark unread" and "reread" write, so there any later change counts as a new start.
    /// </summary>
    public bool Matches(string document, ProgressDto? progress) =>
        progress != null
        && string.Equals(Document, document, StringComparison.OrdinalIgnoreCase)
        && PageNum == progress.PageNum
        && (PageNum > 0 || progress.LastModifiedUtc <= UpdatedUtc)
        && (string.IsNullOrEmpty(progress.BookScrollId) || progress.BookScrollId == BookScrollId);

    /// <summary>Only real places in this book are handed on to other devices; anything else would move them to the start.</summary>
    public static bool IsValid(string progress, float percentage, int sections)
    {
        var match = Regex.Match(progress, @"^/body/DocFragment\[(\d{1,6})\]", RegexOptions.None, TimeSpan.FromSeconds(1));
        return match.Success && int.Parse(match.Groups[1].Value) is var section && section >= 1 && section <= sections
               && percentage is >= 0 and <= 1;
    }
}

public interface IKoreaderPositionStore
{
    Task Save(int userId, int chapterId, KoreaderPosition position, CancellationToken ct = default);
    Task<KoreaderPosition?> Get(int userId, int chapterId, CancellationToken ct = default);
}

/// <summary>
/// Kavita's BookScrollId only holds an element, so the character offset of a KOReader position is lost in conversion.
/// Keeps the original next to the database (config/koreader-positions), which avoids a schema change.
/// Losing a file only costs precision: callers fall back to Kavita's own progress.
/// </summary>
public class KoreaderPositionStore(IDirectoryService directoryService, ILogger<KoreaderPositionStore> logger) : IKoreaderPositionStore
{
    private const int MaxProgressLength = 2048;

    private string Folder => directoryService.FileSystem.Path.Join(directoryService.ConfigDirectory, "koreader-positions");
    private string FilePath(int userId, int chapterId) => directoryService.FileSystem.Path.Join(Folder, $"{userId}-{chapterId}.json");

    public async Task Save(int userId, int chapterId, KoreaderPosition position, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(position.Progress) || position.Progress.Length > MaxProgressLength) return;

        var fs = directoryService.FileSystem;
        var target = FilePath(userId, chapterId);
        var temp = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            fs.Directory.CreateDirectory(Folder);
            await fs.File.WriteAllTextAsync(temp, JsonSerializer.Serialize(position), ct);
            fs.File.Move(temp, target, true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not store the KOReader position for Chapter {ChapterId}", chapterId);
        }
        finally
        {
            if (fs.File.Exists(temp)) fs.File.Delete(temp);
        }
    }

    public async Task<KoreaderPosition?> Get(int userId, int chapterId, CancellationToken ct = default)
    {
        var fs = directoryService.FileSystem;
        var path = FilePath(userId, chapterId);
        try
        {
            return fs.File.Exists(path)
                ? JsonSerializer.Deserialize<KoreaderPosition>(await fs.File.ReadAllTextAsync(path, ct))
                : null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read the KOReader position for Chapter {ChapterId}", chapterId);
            return null;
        }
    }
}
