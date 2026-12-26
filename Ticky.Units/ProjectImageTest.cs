using System.IO.Compression;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Ticky.Base.DTOs;
using AppConstants = Ticky.Base.Constants;

namespace Ticky.Units;

/// <summary>A project's image: setting and removing it, and keeping it in backups.</summary>
public class ProjectImageTest
{
    private static readonly byte[] ImageBytes = Encoding.UTF8.GetBytes("\x89PNG the logo");

    private TestDatabase _db = null!;
    private ProjectService _projects = null!;
    private string[] _existingImages = [];

    private static string ImagesPath => AppConstants.SAVE_UPLOADED_IMAGES_PATH;

    [SetUp]
    public async Task Setup()
    {
        _db = await TestDatabase.CreateAsync();
        _projects = new ProjectService(_db.Factory);

        Directory.CreateDirectory(ImagesPath);
        _existingImages = Directory.GetFiles(ImagesPath);
    }

    [TearDown]
    public void TearDown()
    {
        foreach (var file in NewImages())
            File.Delete(file);

        _db.Dispose();
    }

    /// <summary>The images written since the test started.</summary>
    private List<string> NewImages() => Directory.GetFiles(ImagesPath).Except(_existingImages).ToList();

    private Task<OperationResult<Project>> SetImageAsync(int userId, string name = "logo.png", byte[]? content = null, long? length = null)
    {
        content ??= ImageBytes;
        return _projects.SetImageAsync(_db.ProjectId, userId, new MemoryStream(content), name, length ?? content.Length);
    }

    private async Task<string?> StoredImageAsync(int projectId)
    {
        using var db = _db.CreateDbContext();
        return await db.Projects.Where(x => x.Id == projectId).Select(x => x.ImageFileName).SingleAsync();
    }

    #region Setting and removing

    [Test]
    public async Task SetImage_ProjectAdmin_StoresItUnderANewName()
    {
        var result = await SetImageAsync(_db.ProjectAdminId, "../Our logo.PNG");

        Assert.That(result.Succeeded, Is.True, result.Message);
        var stored = await StoredImageAsync(_db.ProjectId);
        Assert.That(stored, Does.Not.Contain("logo").And.EndsWith(".PNG"));
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(ImagesPath, stored!)), Is.EqualTo(ImageBytes));
    }

    [Test]
    public async Task SetImage_Again_ReplacesTheImage()
    {
        await SetImageAsync(_db.ProjectAdminId);
        var first = await StoredImageAsync(_db.ProjectId);

        await SetImageAsync(_db.ProjectAdminId, "new.webp");

        // The first one is left to the cleanup job, like a replaced profile picture.
        Assert.That(await StoredImageAsync(_db.ProjectId), Is.Not.EqualTo(first).And.EndsWith(".webp"));
    }

    [TestCase("project member", OperationStatus.Forbidden)]
    [TestCase("board admin", OperationStatus.NotFound)]
    [TestCase("outsider", OperationStatus.NotFound)]
    public async Task SetImage_NotAProjectAdmin_RefusedAndWritesNothing(string who, OperationStatus status)
    {
        var userId = who switch
        {
            "project member" => _db.ProjectMemberId,
            "board admin" => _db.BoardAdminId,
            _ => _db.OutsiderId,
        };

        var result = await SetImageAsync(userId);

        Assert.That(result.Status, Is.EqualTo(status));
        Assert.That(await StoredImageAsync(_db.ProjectId), Is.Null);
        Assert.That(NewImages(), Is.Empty);
    }

    [TestCase("logo.svg")]
    [TestCase("page.html")]
    [TestCase("logo")]
    public async Task SetImage_NotAnImageType_RefusedAndWritesNothing(string name)
    {
        var result = await SetImageAsync(_db.ProjectAdminId, name);

        Assert.That(result.Status, Is.EqualTo(OperationStatus.Invalid));
        Assert.That(result.Message, Is.EqualTo(UploadedImageHelper.WRONG_TYPE));
        Assert.That(NewImages(), Is.Empty);
    }

    [Test]
    public async Task SetImage_TooLarge_RefusedAndWritesNothing()
    {
        var result = await SetImageAsync(_db.ProjectAdminId, length: AppConstants.Limits.MAX_IMAGE_SIZE + 1);

        Assert.That(result.Status, Is.EqualTo(OperationStatus.Invalid));
        Assert.That(NewImages(), Is.Empty);
    }

    [Test]
    public void SetImage_LongerThanItSays_FailsAndLeavesNothing()
    {
        var content = new byte[AppConstants.Limits.MAX_IMAGE_SIZE + 1];

        Assert.ThrowsAsync<VerifiedStream.LimitExceededException>(() => SetImageAsync(_db.ProjectAdminId, content: content, length: 10));
        Assert.That(NewImages(), Is.Empty);
    }

    [Test]
    public async Task RemoveImage_ProjectAdmin_ClearsIt()
    {
        await SetImageAsync(_db.ProjectAdminId);

        var result = await _projects.RemoveImageAsync(_db.ProjectId, _db.ProjectAdminId);

        Assert.That(result.Succeeded, Is.True, result.Message);
        Assert.That(await StoredImageAsync(_db.ProjectId), Is.Null);
    }

    [Test]
    public async Task RemoveImage_ProjectMember_Refused()
    {
        await SetImageAsync(_db.ProjectAdminId);

        var result = await _projects.RemoveImageAsync(_db.ProjectId, _db.ProjectMemberId);

        Assert.That(result.Status, Is.EqualTo(OperationStatus.Forbidden));
        Assert.That(await StoredImageAsync(_db.ProjectId), Is.Not.Null);
    }

    #endregion

    #region Export and import

    private async Task<byte[]> ExportAsync(ProjectExportKind kind)
    {
        var export = await new ProjectExportService(_db.Factory, NullLogger<ProjectExportService>.Instance)
            .ExportAsync(_db.ProjectId, _db.ProjectAdminId, kind);
        Assert.That(export.Succeeded, Is.True, export.Message);

        using var copy = new MemoryStream();
        await using var content = export.Value!.Content;
        await content.CopyToAsync(copy);
        return copy.ToArray();
    }

    private async Task<ProjectImportService.ImportResult> ImportAsync(Stream content)
    {
        using var file = (await ProjectImportFile.ReadAsync(content)).Value!;
        var result = await new ProjectImportService(_db.Factory, NullLogger<ProjectImportService>.Instance)
            .ImportAsync(file, _db.ProjectAdminId, new());
        Assert.That(result.Succeeded, Is.True, result.Message);
        return result.Value!;
    }

    /// <summary>The backup with its manifest changed by <paramref name="edit"/> and the image's entry replaced.</summary>
    private static MemoryStream Rewrite(byte[] backup, Func<string, string> edit, string imageEntry)
    {
        using var source = new ZipArchive(new MemoryStream(backup), ZipArchiveMode.Read);
        var output = new MemoryStream();

        using (var target = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in source.Entries)
            {
                using var reader = new StreamReader(entry.Open());
                var content = reader.ReadToEnd();
                var name = entry.FullName.StartsWith(AppConstants.ProjectExport.IMAGES_FOLDER) ? imageEntry : entry.FullName;

                using var writer = new StreamWriter(target.CreateEntry(name).Open());
                writer.Write(entry.FullName == AppConstants.ProjectExport.MANIFEST_ENTRY ? edit(content) : content);
            }
        }

        output.Position = 0;
        return output;
    }

    [Test]
    public async Task Export_Full_PacksTheImage()
    {
        await SetImageAsync(_db.ProjectAdminId);

        using var archive = new ZipArchive(new MemoryStream(await ExportAsync(ProjectExportKind.Full)), ZipArchiveMode.Read);
        var entry = archive.GetEntry($"{AppConstants.ProjectExport.IMAGES_FOLDER}project.png");

        Assert.That(entry, Is.Not.Null);
        using var reader = new StreamReader(archive.GetEntry(AppConstants.ProjectExport.MANIFEST_ENTRY)!.Open());
        Assert.That(await reader.ReadToEndAsync(), Does.Contain("\"imageFile\":\"images/project.png\""));
    }

    [Test]
    public async Task Export_Template_LeavesTheImageOut()
    {
        await SetImageAsync(_db.ProjectAdminId);

        var json = Encoding.UTF8.GetString(await ExportAsync(ProjectExportKind.Template));

        Assert.That(json, Does.Not.Contain("imageFile").And.Not.Contain("images/"));
    }

    [Test]
    public async Task Import_FullBackup_RestoresTheImageAsANewFile()
    {
        await SetImageAsync(_db.ProjectAdminId);
        var original = await StoredImageAsync(_db.ProjectId);

        var result = await ImportAsync(new MemoryStream(await ExportAsync(ProjectExportKind.Full)));
        var restored = await StoredImageAsync(result.ProjectId);

        Assert.That(result.Notes, Is.Empty);
        Assert.That(restored, Is.Not.Null.And.Not.EqualTo(original));
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(ImagesPath, restored!)), Is.EqualTo(ImageBytes));
    }

    [Test]
    public async Task Import_ImageOfAnotherType_IsLeftOut()
    {
        await SetImageAsync(_db.ProjectAdminId);
        var backup = await ExportAsync(ProjectExportKind.Full);
        var before = NewImages().Count;

        var edited = Rewrite(backup, json => json.Replace("images/project.png", "images/project.svg"), "images/project.svg");
        var result = await ImportAsync(edited);

        Assert.That(await StoredImageAsync(result.ProjectId), Is.Null);
        Assert.That(NewImages(), Has.Count.EqualTo(before));
        Assert.That(result.Notes.Single(), Does.StartWith("The project's image was missing from the archive"));
    }

    [Test]
    public async Task Import_BackupAsJsonOnly_LeavesOutTheImage()
    {
        await SetImageAsync(_db.ProjectAdminId);
        using var archive = new ZipArchive(new MemoryStream(await ExportAsync(ProjectExportKind.Full)), ZipArchiveMode.Read);
        await using var json = archive.GetEntry(AppConstants.ProjectExport.MANIFEST_ENTRY)!.Open();

        var result = await ImportAsync(json);

        Assert.That(await StoredImageAsync(result.ProjectId), Is.Null);
        Assert.That(result.Notes, Is.EqualTo(new[] { "Only a backup's ZIP archive has the project's image, so it was left out." }));
    }

    #endregion
}
