using System.IO.Compression;
using System.Text.Json;
using PreviousPractice.Data;
using PreviousPractice.Models;

namespace PreviousPractice.Services;

public sealed record CategoryExportResult(
    string PackageFilePath,
    string CategoryName,
    int QuestionCount,
    int SourceFileCount,
    int ImageCount,
    int MissingImageCount);

public sealed record CategoryImportResult(
    Category Category,
    int QuestionCount,
    int SourceFileCount,
    int ExtractedImageCount);

public static class CategoryPackageService
{
    private const int CurrentFormatVersion = 1;
    private const string ManifestEntryName = "manifest.json";
    private const string ImagesDirectoryPrefix = "images/";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string BuildDefaultPackageFileName(string categoryName, DateTimeOffset? timestamp = null)
    {
        var safeName = SanitizeFileName(string.IsNullOrWhiteSpace(categoryName) ? "category" : categoryName);
        var stamp = (timestamp ?? DateTimeOffset.Now).ToString("yyyyMMdd_HHmm");
        return $"{safeName}_{stamp}.zip";
    }

    public static async Task<CategoryExportResult> ExportCategoryToFileAsync(
        Category category,
        IReadOnlyList<Question> questions,
        string destinationZipPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(category);
        ArgumentNullException.ThrowIfNull(questions);
        if (string.IsNullOrWhiteSpace(destinationZipPath))
        {
            throw new ArgumentException("내보낼 파일 경로가 비어 있습니다.", nameof(destinationZipPath));
        }

        var parentDir = Path.GetDirectoryName(destinationZipPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var tempZipPath = destinationZipPath + ".tmp";
        var imageEntryBySourcePath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var missingImagePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextImageIndex = 1;

        string? RegisterImage(string? sourcePath)
        {
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                return null;
            }

            if (imageEntryBySourcePath.TryGetValue(sourcePath, out var existingEntry))
            {
                return existingEntry;
            }

            if (!File.Exists(sourcePath))
            {
                missingImagePaths.Add(sourcePath);
                return null;
            }

            var extension = Path.GetExtension(sourcePath);
            if (string.IsNullOrWhiteSpace(extension) || extension.Length > 8)
            {
                extension = ".png";
            }

            var entryName = $"{ImagesDirectoryPrefix}img_{nextImageIndex:D4}{extension.ToLowerInvariant()}";
            nextImageIndex++;
            imageEntryBySourcePath[sourcePath] = entryName;
            return entryName;
        }

        var manifestQuestions = questions
            .OrderBy(q => q.SourceFileName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(q => q.Index)
            .Select(q => new PackageQuestionDto
            {
                Index = q.Index,
                SourceFileName = q.SourceFileName ?? string.Empty,
                Type = q.Type,
                Prompt = q.Prompt ?? string.Empty,
                Choices = q.Choices?.ToArray() ?? Array.Empty<string>(),
                CorrectAnswers = q.CorrectAnswers?.ToArray() ?? Array.Empty<string>(),
                ImageEntry = RegisterImage(q.ImagePath),
                ImageTopRatio = q.ImageTopRatio,
                ImageBottomRatio = q.ImageBottomRatio,
                ImageSegments = (q.ImageSegments ?? Array.Empty<QuestionImageSegment>())
                    .Select(s => new PackageImageSegmentDto
                    {
                        PageIndex = s.PageIndex,
                        ImageEntry = RegisterImage(s.ImagePath),
                        ImageLeftRatio = s.ImageLeftRatio,
                        ImageTopRatio = s.ImageTopRatio,
                        ImageRightRatio = s.ImageRightRatio,
                        ImageBottomRatio = s.ImageBottomRatio,
                        ImagePixelWidth = s.ImagePixelWidth,
                        ImagePixelHeight = s.ImagePixelHeight
                    })
                    .ToArray()
            })
            .ToArray();

        var manifest = new CategoryPackageManifest
        {
            FormatVersion = CurrentFormatVersion,
            CategoryName = category.Name?.Trim() ?? string.Empty,
            ExportedAtUtc = DateTimeOffset.UtcNow,
            Questions = manifestQuestions
        };

        try
        {
            if (File.Exists(tempZipPath))
            {
                File.Delete(tempZipPath);
            }

            await using (var fileStream = new FileStream(
                             tempZipPath,
                             FileMode.Create,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 81920,
                             useAsync: true))
            using (var archive = new ZipArchive(fileStream, ZipArchiveMode.Create, leaveOpen: false))
            {
                var manifestEntry = archive.CreateEntry(ManifestEntryName, CompressionLevel.Optimal);
                await using (var manifestStream = manifestEntry.Open())
                {
                    await JsonSerializer.SerializeAsync(
                        manifestStream,
                        manifest,
                        SerializerOptions,
                        cancellationToken).ConfigureAwait(false);
                }

                foreach (var (sourcePath, entryName) in imageEntryBySourcePath)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var imageEntry = archive.CreateEntry(entryName, CompressionLevel.NoCompression);
                    await using var destinationStream = imageEntry.Open();
                    await using var sourceStream = new FileStream(
                        sourcePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        bufferSize: 81920,
                        useAsync: true);
                    await sourceStream.CopyToAsync(destinationStream, cancellationToken).ConfigureAwait(false);
                }
            }

            File.Move(tempZipPath, destinationZipPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempZipPath))
            {
                try
                {
                    File.Delete(tempZipPath);
                }
                catch
                {
                }
            }

            throw;
        }

        var sourceFileCount = manifestQuestions
            .Select(q => q.SourceFileName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        return new CategoryExportResult(
            destinationZipPath,
            manifest.CategoryName,
            manifestQuestions.Length,
            sourceFileCount,
            imageEntryBySourcePath.Count,
            missingImagePaths.Count);
    }

    public static async Task<CategoryImportResult> ImportCategoryFromStreamAsync(
        Stream zipStream,
        IPracticeRepository repository,
        string imageStorageRoot,
        bool overwriteExistingSourceFiles = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(zipStream);
        ArgumentNullException.ThrowIfNull(repository);
        if (string.IsNullOrWhiteSpace(imageStorageRoot))
        {
            throw new ArgumentException("이미지 저장 경로가 비어 있습니다.", nameof(imageStorageRoot));
        }

        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
        var manifestEntry = archive.GetEntry(ManifestEntryName)
            ?? throw new InvalidDataException("유효한 카테고리 패키지 파일이 아닙니다(manifest.json 누락).");

        CategoryPackageManifest? manifest;
        await using (var manifestStream = manifestEntry.Open())
        {
            manifest = await JsonSerializer.DeserializeAsync<CategoryPackageManifest>(
                manifestStream,
                SerializerOptions,
                cancellationToken).ConfigureAwait(false);
        }

        if (manifest == null || string.IsNullOrWhiteSpace(manifest.CategoryName))
        {
            throw new InvalidDataException("카테고리 패키지 메타데이터가 올바르지 않습니다.");
        }

        if (manifest.FormatVersion > CurrentFormatVersion)
        {
            throw new NotSupportedException($"지원하지 않는 패키지 버전입니다(v{manifest.FormatVersion}). 앱을 최신 버전으로 업데이트해 주세요.");
        }

        var bundleDirectory = Path.Combine(
            imageStorageRoot,
            $"{SanitizeFileName(manifest.CategoryName)}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(bundleDirectory);

        var extractedPathByEntry = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var fullBundleRoot = Path.GetFullPath(bundleDirectory);
        if (!fullBundleRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            fullBundleRoot += Path.DirectorySeparatorChar;
        }

        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.Name) ||
                !entry.FullName.StartsWith(ImagesDirectoryPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var safeFileName = Path.GetFileName(entry.Name);
            if (string.IsNullOrWhiteSpace(safeFileName))
            {
                continue;
            }

            var targetPath = Path.GetFullPath(Path.Combine(bundleDirectory, safeFileName));
            if (!targetPath.StartsWith(fullBundleRoot, StringComparison.Ordinal))
            {
                continue;
            }

            await using var entryStream = entry.Open();
            await using var outStream = new FileStream(
                targetPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true);
            await entryStream.CopyToAsync(outStream, cancellationToken).ConfigureAwait(false);
            extractedPathByEntry[entry.FullName] = targetPath;
        }

        var category = await repository.AddOrGetCategoryAsync(manifest.CategoryName.Trim()).ConfigureAwait(false);
        var incomingQuestions = manifest.Questions ?? Array.Empty<PackageQuestionDto>();
        var groupedBySource = incomingQuestions
            .GroupBy(
                q => string.IsNullOrWhiteSpace(q.SourceFileName) ? "가져온 문항" : q.SourceFileName.Trim(),
                StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var totalImportedQuestions = 0;
        foreach (var group in groupedBySource)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var questionsToSave = group.Select(dto =>
            {
                var segments = (dto.ImageSegments ?? Array.Empty<PackageImageSegmentDto>())
                    .Select(s => new QuestionImageSegment
                    {
                        PageIndex = s.PageIndex,
                        ImagePath = ResolveExtractedImagePath(s.ImageEntry, extractedPathByEntry),
                        ImageLeftRatio = s.ImageLeftRatio,
                        ImageTopRatio = s.ImageTopRatio,
                        ImageRightRatio = s.ImageRightRatio,
                        ImageBottomRatio = s.ImageBottomRatio,
                        ImagePixelWidth = s.ImagePixelWidth,
                        ImagePixelHeight = s.ImagePixelHeight
                    })
                    .ToArray();

                var primaryImagePath = ResolveExtractedImagePath(dto.ImageEntry, extractedPathByEntry)
                                       ?? segments.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.ImagePath))?.ImagePath;

                return new Question
                {
                    CategoryId = category.Id,
                    SourceFileName = group.Key,
                    Index = dto.Index,
                    Type = dto.Type,
                    Prompt = dto.Prompt ?? string.Empty,
                    Choices = dto.Choices?.ToArray() ?? Array.Empty<string>(),
                    CorrectAnswers = dto.CorrectAnswers?.ToArray() ?? Array.Empty<string>(),
                    ImageSegments = segments,
                    ImagePath = primaryImagePath,
                    ImageTopRatio = dto.ImageTopRatio,
                    ImageBottomRatio = dto.ImageBottomRatio
                };
            }).ToArray();

            await repository.SaveImportedQuestionsAsync(
                category.Id,
                group.Key,
                questionsToSave,
                overwriteBySourceFile: overwriteExistingSourceFiles,
                updateExistingCorrectAnswers: true).ConfigureAwait(false);

            totalImportedQuestions += questionsToSave.Length;
        }

        return new CategoryImportResult(
            category,
            totalImportedQuestions,
            groupedBySource.Length,
            extractedPathByEntry.Count);
    }

    private static string? ResolveExtractedImagePath(
        string? entryName,
        IReadOnlyDictionary<string, string> extractedPathByEntry)
    {
        if (string.IsNullOrWhiteSpace(entryName))
        {
            return null;
        }

        return extractedPathByEntry.TryGetValue(entryName, out var path)
            ? path
            : null;
    }

    private static string SanitizeFileName(string raw)
    {
        var invalidChars = Path.GetInvalidFileNameChars();
        var cleaned = new string(raw
            .Trim()
            .Select(ch => invalidChars.Contains(ch) ? '_' : ch)
            .ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "category" : cleaned;
    }

    private sealed class CategoryPackageManifest
    {
        public int FormatVersion { get; set; } = CurrentFormatVersion;
        public string CategoryName { get; set; } = string.Empty;
        public DateTimeOffset ExportedAtUtc { get; set; }
        public PackageQuestionDto[] Questions { get; set; } = Array.Empty<PackageQuestionDto>();
    }

    private sealed class PackageQuestionDto
    {
        public int Index { get; set; }
        public string SourceFileName { get; set; } = string.Empty;
        public QuestionType Type { get; set; }
        public string Prompt { get; set; } = string.Empty;
        public string[] Choices { get; set; } = Array.Empty<string>();
        public string[] CorrectAnswers { get; set; } = Array.Empty<string>();
        public string? ImageEntry { get; set; }
        public double ImageTopRatio { get; set; }
        public double ImageBottomRatio { get; set; } = 1d;
        public PackageImageSegmentDto[] ImageSegments { get; set; } = Array.Empty<PackageImageSegmentDto>();
    }

    private sealed class PackageImageSegmentDto
    {
        public int PageIndex { get; set; }
        public string? ImageEntry { get; set; }
        public double ImageLeftRatio { get; set; }
        public double ImageTopRatio { get; set; }
        public double ImageRightRatio { get; set; } = 1d;
        public double ImageBottomRatio { get; set; } = 1d;
        public int ImagePixelWidth { get; set; }
        public int ImagePixelHeight { get; set; }
    }
}
