using System.IO.Compression;
using PreviousPractice.Data;
using PreviousPractice.Models;
using PreviousPractice.Services;

namespace PreviousPractice.Tests;

public sealed class CategoryPackageServiceTests
{
    [Fact]
    public async Task ExportAndImportRoundTrip_TransfersQuestionsAnswersAndDeduplicatedImages()
    {
        var pcDir = Path.Combine(Path.GetTempPath(), $"pp-export-pc-{Guid.NewGuid():N}");
        var mobileDir = Path.Combine(Path.GetTempPath(), $"pp-import-mobile-{Guid.NewGuid():N}");
        Directory.CreateDirectory(pcDir);
        Directory.CreateDirectory(mobileDir);

        try
        {
            var sharedPagePng = Path.Combine(pcDir, "page1.png");
            var sampleBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 };
            await File.WriteAllBytesAsync(sharedPagePng, sampleBytes);

            var pcRepo = new PracticeRepository(Path.Combine(pcDir, "store.json"));
            var pcCategory = await pcRepo.AddOrGetCategoryAsync("컴퓨터과학개론");

            var q1 = new Question
            {
                CategoryId = pcCategory.Id,
                SourceFileName = "2017_컴퓨터과학개론.pdf",
                Index = 36,
                Type = QuestionType.MultipleChoice,
                Prompt = "36번 문항",
                CorrectAnswers = ["1"],
                ImagePath = sharedPagePng,
                ImageTopRatio = 0.1,
                ImageBottomRatio = 0.3,
                ImageSegments =
                [
                    new QuestionImageSegment
                    {
                        PageIndex = 1,
                        ImagePath = sharedPagePng,
                        ImageLeftRatio = 0.05,
                        ImageTopRatio = 0.1,
                        ImageRightRatio = 0.48,
                        ImageBottomRatio = 0.3,
                        ImagePixelWidth = 1800,
                        ImagePixelHeight = 2500
                    }
                ]
            };
            var q2 = new Question
            {
                CategoryId = pcCategory.Id,
                SourceFileName = "2019_컴퓨터과학개론.pdf",
                Index = 69,
                Type = QuestionType.MultipleChoice,
                Prompt = "69번 복수정답 문항",
                CorrectAnswers = ["2", "4"],
                ImagePath = sharedPagePng,
                ImageTopRatio = 0.4,
                ImageBottomRatio = 0.6,
                ImageSegments =
                [
                    new QuestionImageSegment
                    {
                        PageIndex = 1,
                        ImagePath = sharedPagePng,
                        ImageLeftRatio = 0.52,
                        ImageTopRatio = 0.4,
                        ImageRightRatio = 0.95,
                        ImageBottomRatio = 0.6,
                        ImagePixelWidth = 1800,
                        ImagePixelHeight = 2500
                    }
                ]
            };

            await pcRepo.SaveImportedQuestionsAsync(pcCategory.Id, q1.SourceFileName, [q1], overwriteBySourceFile: true);
            await pcRepo.SaveImportedQuestionsAsync(pcCategory.Id, q2.SourceFileName, [q2], overwriteBySourceFile: true);

            var zipPath = Path.Combine(pcDir, CategoryPackageService.BuildDefaultPackageFileName(pcCategory.Name));
            var pcQuestions = await pcRepo.GetQuestionsAsync(pcCategory.Id);
            var exportResult = await CategoryPackageService.ExportCategoryToFileAsync(pcCategory, pcQuestions, zipPath);

            Assert.True(File.Exists(zipPath));
            Assert.Equal("컴퓨터과학개론", exportResult.CategoryName);
            Assert.Equal(2, exportResult.QuestionCount);
            Assert.Equal(2, exportResult.SourceFileCount);
            Assert.Equal(1, exportResult.ImageCount); // deduplicated
            Assert.Equal(0, exportResult.MissingImageCount);

            var mobileRepo = new PracticeRepository(Path.Combine(mobileDir, "store.json"));
            var mobileImagesRoot = Path.Combine(mobileDir, "ImportedCategoryImages");
            await using var zipStream = File.OpenRead(zipPath);
            var importResult = await CategoryPackageService.ImportCategoryFromStreamAsync(
                zipStream,
                mobileRepo,
                mobileImagesRoot);

            Assert.Equal("컴퓨터과학개론", importResult.Category.Name);
            Assert.Equal(2, importResult.QuestionCount);
            Assert.Equal(2, importResult.SourceFileCount);
            Assert.Equal(1, importResult.ExtractedImageCount);

            var importedQuestions = await mobileRepo.GetQuestionsAsync(importResult.Category.Id);
            Assert.Equal(2, importedQuestions.Count);

            var importedQ1 = importedQuestions.Single(x => x.Index == 36);
            var importedQ2 = importedQuestions.Single(x => x.Index == 69);
            Assert.Equal(["1"], importedQ1.CorrectAnswers);
            Assert.Equal(["2", "4"], importedQ2.CorrectAnswers);
            Assert.NotNull(importedQ1.ImagePath);
            Assert.True(File.Exists(importedQ1.ImagePath));
            Assert.StartsWith(mobileImagesRoot, importedQ1.ImagePath, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(sampleBytes, await File.ReadAllBytesAsync(importedQ1.ImagePath!));
            Assert.Single(importedQ1.ImageSegments);
            Assert.Equal(importedQ1.ImagePath, importedQ1.ImageSegments[0].ImagePath);
            Assert.Equal(0.05, importedQ1.ImageSegments[0].ImageLeftRatio, 3);
            Assert.Equal(0.48, importedQ1.ImageSegments[0].ImageRightRatio, 3);
        }
        finally
        {
            if (Directory.Exists(pcDir)) Directory.Delete(pcDir, recursive: true);
            if (Directory.Exists(mobileDir)) Directory.Delete(mobileDir, recursive: true);
        }
    }

    [Fact]
    public async Task ImportCategory_ThrowsOnZipWithoutManifest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"pp-bad-zip-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var zipPath = Path.Combine(tempDir, "invalid.zip");
            using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                archive.CreateEntry("other.txt");
            }

            var repo = new PracticeRepository(Path.Combine(tempDir, "store.json"));
            await using var stream = File.OpenRead(zipPath);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                CategoryPackageService.ImportCategoryFromStreamAsync(stream, repo, Path.Combine(tempDir, "imgs")));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
